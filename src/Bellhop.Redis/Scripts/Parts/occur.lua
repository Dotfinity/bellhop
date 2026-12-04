-- Part of the scripts that decide a recurring job's occurrences (write-recurring and decide-occurrences): creates an
-- occurrence and decides it by its overlap policy against the earlier ones, starts the earliest waiting one, and skips
-- the waiting ones. It uses Parts/resolve.lua, Parts/outcome.lua, Parts/cancel.lua, Parts/create.lua and
-- Parts/alert.lua, which come before it. An occurrence that starts gets a new Enqueued job, created from its create
-- record as create-jobs creates one, with the fields 'recurring' (the recurring job's name) and 'occurrence' (the
-- occurrence's id), and its start is logged with its lateness for the alert rules that watch late occurrences.
-- The occurrence block, at ARGV position o: o the recurring job's name; o+1 to o+6 the KEYS positions of its
-- occurrences hash, waiting set, active set and outcome hash, the namespace's set of recurring jobs with a waiting
-- occurrence and its occurrence sequence counter; o+7 the KEYS position of the job sequence counter; o+8 the job
-- sequence number the store read; o+9 the number of id slots; o+10 the KEYS position of the first: slot k is the job of
-- sequence number o+8 + k, whose hash, history, entries set and continuations are at o+10 + 4 * (k - 1) and the three
-- positions after it; o+11 what follows the zero-padded sequence number in an id; o+12 the namespace's wake channel;
-- o+13 and o+14 the ends of the Cancelled transitions, after the state the job came from, of a job cancelled for a later
-- occurrence (reason Cancelled) and of an Unroutable one superseded (reason Superseded); o+15 and o+16 the KEYS
-- positions of the Cancelled index and the finished set of Cancelled jobs; o+17 the expiry of Cancelled jobs in
-- whole seconds; o+18 the ARGV position a of the alert block (Parts/alert.lua), followed by a+2 to a+5 the KEYS
-- positions of the occurrence starts' log and its readers and the misses' log and its readers, and a+6 the KEYS
-- position of the recurring job's occurrence ids, which every occurrence created enters; o+19 the number a
-- missing job or occurrence counter starts from, never below the call's time, so after a flush no new id is below one
-- given before it; o+20 the number of waiting occurrences the store read, then their ids, oldest first; then the number
-- of active occurrences it read, then for each, oldest first, its id and the ARGV position of its job's cancel record
-- (Parts/cancel.lua), or '0' when its job is not stored.
-- A decision record, at ARGV position d: d the overlap policy (0 Skip, 1 Queue, 2 Allow, 3 CancelPrevious); d+1 the most
-- occurrences that may wait; d+2 the time the occurrence is for, or '' for the call's time; d+3 the job, packed as the
-- store keeps a waiting occurrence's; d+4 the ARGV position of the job's create record (create-jobs' layout, in
-- Enqueued).
-- A decision, as the functions return it: {the occurrence's id, its state, its scheduled time, its job's id or '', its
-- skip reason or '', its job's fields and values or {}, the cancellations it made, each {the job's id, the reply of
-- cancel.job}}.

local occur = { waiting = {}, active = {}, wake = {}, woken = {} }

-- Whether the set at KEYS position k holds exactly the ids listed.
local function occurHolds(k, ids)
  if redis.call('ZCARD', KEYS[k]) ~= #ids then
    return false
  end
  for _, id in ipairs(ids) do
    if not redis.call('ZSCORE', KEYS[k], id) then
      return false
    end
  end
  return true
end

-- Reads the occurrence block at ARGV position o; false when what the store read has changed since, or the id slots it
-- named cannot hold the creating jobs the call may create.
function occur.read(o, creating)
  local g = occur
  g.name = ARGV[o]
  g.ok = tonumber(ARGV[o + 1])
  g.wk = tonumber(ARGV[o + 2])
  g.ak = tonumber(ARGV[o + 3])
  g.uk = tonumber(ARGV[o + 4])
  g.nk = tonumber(ARGV[o + 5])
  g.sk = tonumber(ARGV[o + 6])
  g.jobSequence = tonumber(ARGV[o + 7])
  g.base = tonumber(ARGV[o + 8])
  g.slots = tonumber(ARGV[o + 9])
  g.first = tonumber(ARGV[o + 10])
  g.suffix = ARGV[o + 11]
  g.channel = ARGV[o + 12]
  g.cancelled = ARGV[o + 13]
  g.superseded = ARGV[o + 14]
  g.cancelledIndex = tonumber(ARGV[o + 15])
  g.finishedCancelled = tonumber(ARGV[o + 16])
  g.expiry = ARGV[o + 17]
  g.alertBlock = tonumber(ARGV[o + 18])
  g.start = ARGV[o + 19]
  g.ik = tonumber(ARGV[g.alertBlock + 6])
  alert.read(g.alertBlock)
  local a = o + 20
  local count = tonumber(ARGV[a])
  for i = 1, count do
    g.waiting[i] = ARGV[a + i]
  end
  a = a + count + 1
  count = tonumber(ARGV[a])
  local activeIds = {}
  for i = 1, count do
    local entry = { id = ARGV[a + 2 * i - 1] }
    local c = tonumber(ARGV[a + 2 * i])
    if c > 0 then
      entry.job = cancel.read(c)
    end
    g.active[i] = entry
    activeIds[i] = entry.id
  end

  if not occurHolds(g.wk, g.waiting) or not occurHolds(g.ak, activeIds) then
    return false
  end
  if creating > 0 then
    local sk = g.jobSequence
    local current = tonumber(redis.call('GET', KEYS[sk]) or g.start)
    if current < g.base or current + creating > g.base + g.slots then
      return false
    end
  end
  return true
end

-- The next number of the counter at KEYS position k, which starts from the block's start when it is missing. SET is
-- allowed only with NX and PX, so SET NX with a PX of a hundred years stands for a plain SET; INCR keeps the expiry.
local function occurNext(k)
  if not redis.call('GET', KEYS[k]) then
    redis.call('SET', KEYS[k], occur.start, 'NX', 'PX', '3155760000000')
  end
  return redis.call('INCR', KEYS[k])
end

local function occurWake(channel)
  if not occur.woken[channel] then
    occur.woken[channel] = true
    occur.wake[#occur.wake + 1] = channel
  end
end

-- The state of an active occurrence's job; false once the job is gone, when the occurrence leaves the active set.
local function occurJobState(entry)
  local state = false
  if entry.job then
    local jk = entry.job.jk
    state = redis.call('HGET', KEYS[jk], 'state')
  end
  if not state and not entry.gone then
    entry.gone = true
    local ak = occur.ak
    redis.call('ZREM', KEYS[ak], entry.id)
  end
  return state
end

-- Whether an active occurrence's job holds later occurrences back: it is stored and unfinished, and not Unroutable.
local function occurInTheWay(entry)
  local state = occurJobState(entry)
  return state and state ~= '3' and state ~= '5' and state ~= '6' and state ~= '8'
end

-- Whether an occurrence created before the one with the given id holds it back: one waiting, or one in the way.
local function occurBlocked(before)
  for _, id in ipairs(occur.waiting) do
    if tonumber(id) < before then
      return true
    end
  end
  for _, entry in ipairs(occur.active) do
    if tonumber(entry.id) < before and occurInTheWay(entry) then
      return true
    end
  end
  return false
end

-- Starts occurrence id, for the scheduled time, with the job of the create record at ARGV position r: creates the job
-- in the next id slot, records the occurrence started with it, and supersedes the Unroutable jobs of the occurrences
-- created before it, adding those cancellations to the list given. Returns the job's id and the KEYS position of its
-- hash.
local function occurStart(id, scheduled, r, cancellations)
  local g = occur
  local qk = g.jobSequence
  local seq = occurNext(qk)
  local job = string.format('%019d', seq) .. g.suffix
  local score = string.format('%.0f', seq)
  local jk = g.first + 4 * (seq - g.base - 1)
  local hk = jk + 1
  local ek = jk + 2
  local ik = tonumber(ARGV[r + 2])
  create.store(r, jk, ek, job, score, '1')
  redis.call('HSET', KEYS[jk], 'recurring', g.name, 'occurrence', id)
  redis.call('ZADD', KEYS[ik], score, job)
  create.enqueue(r, jk, job)
  redis.call('RPUSH', KEYS[hk], '1:1' .. ARGV[r + 11] .. '~')
  local lateness = string.format('%.0f', tonumber(ARGV[1]) - tonumber(scheduled))
  alert.log(tonumber(ARGV[g.alertBlock + 2]), tonumber(ARGV[g.alertBlock + 3]), job .. ':' .. id .. ':' .. lateness .. ':' .. g.name)
  occurWake(g.channel)
  occurWake(ARGV[r + 12])

  local ok = g.ok
  local ak = g.ak
  redis.call('HSET', KEYS[ok], id, '1:' .. scheduled .. ':' .. job .. ':')
  redis.call('ZADD', KEYS[ak], id, id)
  for _, entry in ipairs(g.active) do
    if tonumber(entry.id) < tonumber(id) and occurJobState(entry) == '8' then
      local reply = cancel.job(entry.job, g.superseded)
      if reply and reply[2] == 1 then
        cancellations[#cancellations + 1] = { entry.job.id, reply }
      end
    end
  end

  -- A later decision of the same call may cancel the job, which is Enqueued and has nothing awaiting it yet.
  local wc, wr = create.waiting(r)
  g.active[#g.active + 1] = {
    id = id,
    job = {
      id = job, jk = jk, hk = hk, ready = tonumber(ARGV[r + 3]), priorities = tonumber(ARGV[r + 4]),
      enqueued = tonumber(ARGV[r + 5]), enqueuedIndex = ik, cancelledIndex = g.cancelledIndex, finished = g.finishedCancelled,
      result = 0, log = 0, expiry = g.expiry, priority = ARGV[r + 1], uk = 0, parent = 0, batch = 0, awaited = 0,
      occurrences = g.ok, active = g.ak, outcome = g.uk, waitingConcurrency = wc, waitingRate = wr,
    },
  }
  return job, jk
end

-- Creates an occurrence from the decision record at ARGV position d and decides it: it starts when nothing holds it
-- back or its policy is Allow or CancelPrevious, which first cancels every earlier occurrence's job in the way; it waits
-- under Queue while fewer than the most that may wait do; otherwise it is skipped, for Overlap ('0') or QueueFull ('1'),
-- and recorded as the last outcome. Returns the decision.
function occur.decide(d)
  local g = occur
  local policy = ARGV[d]
  local scheduled = ARGV[d + 2]
  if scheduled == '' then
    scheduled = ARGV[1]
  end
  local sk = g.sk
  local ok = g.ok
  local id = string.format('%.0f', occurNext(sk))
  local ik = g.ik
  redis.call('ZADD', KEYS[ik], id, id)
  if policy == '2' or policy == '3' or not occurBlocked(tonumber(id)) then
    local cancellations = {}
    if policy == '3' then
      for _, entry in ipairs(g.active) do
        if entry.job and occurInTheWay(entry) then
          local reply = cancel.job(entry.job, g.cancelled)
          if reply then
            cancellations[#cancellations + 1] = { entry.job.id, reply }
          end
        end
      end
    end
    local job, jk = occurStart(id, scheduled, tonumber(ARGV[d + 4]), cancellations)
    return { id, '1', scheduled, job, '', redis.call('HGETALL', KEYS[jk]), cancellations }
  end

  if policy == '1' and #g.waiting < tonumber(ARGV[d + 1]) then
    local wk = g.wk
    local nk = g.nk
    redis.call('HSET', KEYS[ok], id, '0:' .. scheduled .. '::', 'job:' .. id, ARGV[d + 3])
    redis.call('ZADD', KEYS[wk], id, id)
    redis.call('SADD', KEYS[nk], g.name)
    g.waiting[#g.waiting + 1] = id
    return { id, '0', scheduled, '', '', {}, {} }
  end

  local skip = '0'
  if policy == '1' then
    skip = '1'
  end
  redis.call('HSET', KEYS[ok], id, '2:' .. scheduled .. '::' .. skip)
  outcome.record(g.uk, '3', id, scheduled, '', skip)
  return { id, '2', scheduled, '', skip, {}, {} }
end

-- Takes the earliest waiting occurrence out of the waiting ones; returns its id and scheduled time.
local function occurTakeWaiting()
  local g = occur
  local ok = g.ok
  local wk = g.wk
  local nk = g.nk
  local id = table.remove(g.waiting, 1)
  local record = redis.call('HGET', KEYS[ok], id)
  redis.call('ZREM', KEYS[wk], id)
  redis.call('HDEL', KEYS[ok], 'job:' .. id)
  if #g.waiting == 0 then
    redis.call('SREM', KEYS[nk], g.name)
  end
  local scheduled = ARGV[1]
  if record then
    scheduled = outcome.scheduled(record)
  end
  return id, scheduled
end

-- Skips up to max of the waiting occurrences, oldest first, for the reason given (2 Paused, 3 Orphaned, 4 Removed),
-- recording the last one skipped as the last outcome. Returns their decisions.
function occur.skipWaiting(reason, max)
  local g = occur
  local ok = g.ok
  local skipped = {}
  while #skipped < max and #g.waiting > 0 do
    local id, scheduled = occurTakeWaiting()
    redis.call('HSET', KEYS[ok], id, '2:' .. scheduled .. '::' .. reason)
    skipped[#skipped + 1] = { id, '2', scheduled, '', reason, {}, {} }
  end
  if #skipped > 0 then
    local last = skipped[#skipped]
    outcome.record(g.uk, '3', last[1], last[3], '', reason)
  end
  if #g.waiting == 0 then
    local nk = g.nk
    redis.call('SREM', KEYS[nk], g.name)
  end
  return skipped
end

-- Starts the earliest waiting occurrence, with the job of the create record at ARGV position r, when no occurrence
-- created before it holds it back. Returns its decision, or nil when it waits on or none waits.
function occur.startFirst(r)
  local g = occur
  local first = g.waiting[1]
  if not first then
    local nk = g.nk
    redis.call('SREM', KEYS[nk], g.name)
    return nil
  end
  if occurBlocked(tonumber(first)) then
    return nil
  end
  local id, scheduled = occurTakeWaiting()
  local cancellations = {}
  local job, jk = occurStart(id, scheduled, r, cancellations)
  return { id, '1', scheduled, job, '', redis.call('HGETALL', KEYS[jk]), cancellations }
end

function occur.publish()
  for c = 1, #occur.wake do
    redis.call('PUBLISH', occur.wake[c], '1')
  end
end
