-- Creates the jobs of one create call, one job, a bulk call's, a continuation, a chain or a batch, each under the
-- namespace's next sequence number, but a job whose unique key an active job, or an earlier job of the call, holds.
-- Parts/create.lua writes each job from its record. A store's first create also records its namespace in the
-- store-wide register of namespaces, which the alert rules read, in the same step: so the script spans store-wide keys.
-- KEYS[1] the sequence counter; every other key at the position the arguments give; the register of namespaces is the
-- only store-wide one.
-- ARGV[1] the call's time; ARGV[2] the sequence number the store read, or ARGV[11] when it read none; ARGV[3] the
-- number of id slots; ARGV[4] the KEYS position of the first slot: slot k is the job of sequence number ARGV[2] + k,
-- and its job hash, history, entries set and continuations are at ARGV[4] + 4 * (k - 1) and the three positions after
-- it; ARGV[5] the number of jobs; ARGV[6] what follows the zero-padded sequence number in an id; ARGV[7] the
-- namespace's wake channel; ARGV[8] the ARGV position x of the extension, or '0' when no job continues another or
-- belongs to a batch; ARGV[9] the KEYS position of the register of namespaces, or '0' when the store recorded its
-- namespace already; ARGV[10] the namespace; ARGV[11] the number a missing sequence counter starts from, never below
-- the call's time, so after a flush no new id is below one given before it; ARGV[11 + j] the ARGV position r of job j's
-- record.
-- The extension: x to x+2 the KEYS positions of the Awaiting and Cancelled indexes and the finished set of Cancelled
-- jobs; x+3 the expiry of Cancelled jobs in whole seconds; x+4 the time and the node of the transitions, packed;
-- x+5 '1' when the call creates a batch; x+6 its name; x+7 the KEYS position of the batch sequence counter; x+8 the
-- batch sequence number the store read; x+9 the number of batch id slots; x+10 the KEYS position of the first: batch
-- slot k is the batch of sequence number x+8 + k, whose hash, members and continuations are at x+10 + 3 * (k - 1) and
-- the two positions after it; x+11 the KEYS position of the finished batches; x+12 the KEYS position of the set of
-- children of the first id slot, slot k's at x+12 + (k - 1), or '0' when no job is a chain step.
-- A record: r the state to create the job in: '0' Scheduled, '1' Enqueued, '7' Awaiting (a chain step), 'p' as its
-- parent's state decides (a continuation), 'b' Awaiting while the batch has members, Enqueued otherwise (a batch
-- continuation); r+1 the priority; r+2 the KEYS position of the state's index (the Enqueued index for all but '0');
-- r+3 that of the ready list, or of the scheduled set for a scheduled job; r+4 and r+5 those of the queue's priorities
-- and of the enqueued set, '0' for a scheduled job; r+6 the scheduled time, or ''; r+7 the KEYS position of the unique
-- key, or '0'; r+8 the holder the store read, or ''; r+9 the KEYS position of that holder's hash, or '0'; r+10 the
-- duplicate policy: 'i' leaves the holder, 'e' fails the whole call, 'r' moves a scheduled holder's time; r+11 the
-- middle of the Created transition; r+12 the queue's wake channel; r+13 to r+18 the name, queue, payload, max attempts,
-- retry delays and timeout; r+19 the number of further fields, then each field and its value; then the number of index
-- entries, then for each the KEYS position of its set and the member the entries set records; then the number of its
-- tags, the KEYS positions of the namespace's tags and of its tag counter ('0' twice for a job with no tag), and each
-- tag; then the KEYS positions of the namespace's queues and of their names in byte order, and of the namespace's sets
-- of the jobs waiting for the job's concurrency key and for its rate-limit key ('0' for a key it lacks); then, when the
-- call has the extension, t the continuation condition, or ''; t+1 what the job continues: '' nothing, 'k' a stored
-- job, or the number of the record before it, a chain's step; t+2 and t+3 the KEYS positions of the stored job's hash
-- and continuations; t+4 the KEYS position of the continuations of the holder the store read, or '0'; t+5 '1' when the
-- job it continues had a correlation id as the store read it, and t+6 that id; t+7 '1' when the store read the job's
-- key held by an active job; t+8 'm' for a batch member, 'c' for a batch continuation, '' otherwise; t+9 the KEYS
-- position of the set of children of the holder the store read, or '0'.
-- A job with a parent id enters its parent's set of children by its index entries; a chain step, whose parent the
-- script decides, enters the set of the job the step before it stands for, and records it in its entries set.
-- Returns 'STALE' when what the store read has changed, so it reads again; 'NOPARENT' when the job a continuation
-- continues is not stored, having written nothing; {'ERROR', j, holder, then the outcome of each job before j} when the
-- policy of job j is 'e' and an active job, or an earlier job of the call, holds its key, having written nothing;
-- otherwise, per job in order, 'c', the state and ':' with the new job's id, 'd:' and the id of the job holding its
-- key, or 'r:' and the id of the scheduled holder whose time it moved; then, for a batch, its id and its state.

local function int(n)
  return string.format('%.0f', n)
end

-- Scheduled, Enqueued, Processing, Failed, Awaiting and Unroutable jobs hold their unique keys.
local active = { ['0'] = true, ['1'] = true, ['2'] = true, ['4'] = true, ['7'] = true, ['8'] = true }

local now = ARGV[1]
local base = tonumber(ARGV[2])
local first = tonumber(ARGV[4])
local count = tonumber(ARGV[5])
local x = tonumber(ARGV[8])
local stored = redis.call('GET', KEYS[1])
local current = tonumber(stored or ARGV[11])

local function idOf(seq)
  return string.format('%019d', seq) .. ARGV[6]
end

-- The ARGV position of the extension of record r: after its fields, its entries, its tags, its queues' positions and
-- its waiting sets'.
local function tail(r)
  local e = r + 20 + 2 * tonumber(ARGV[r + 19])
  local g = e + 1 + 2 * tonumber(ARGV[e])
  return g + 7 + tonumber(ARGV[g])
end

-- Whether the correlation id of the hash at KEYS position k is the one the store read.
local function sameCorrelation(k, t)
  local correlation = redis.call('HGET', KEYS[k], 'correlation')
  if correlation then
    return ARGV[t + 5] == '1' and correlation == ARGV[t + 6]
  end
  return ARGV[t + 5] ~= '1'
end

-- Every key is decided before anything is written, so a call that fails writes nothing. A job not created stands for
-- the job that holds its key, which a chain's next step continues.
local decided = {}
local outcomes = {}

-- The refusal of job j, whose key the holder holds, with what the jobs before it would have been.
local function refuse(j, holder)
  local reply = { 'ERROR', j, holder }
  for k = 1, j - 1 do
    reply[#reply + 1] = outcomes[k]
  end
  return reply
end

local seqs = {}
local stands = {}
local parentStates = {}
local taken = {}
local creating = 0
local members = 0
for j = 1, count do
  local r = tonumber(ARGV[11 + j])
  local t = 0
  if x > 0 then
    t = tail(r)
  end
  if t > 0 and ARGV[t + 1] == 'k' then
    local pk = tonumber(ARGV[t + 2])
    local state = redis.call('HGET', KEYS[pk], 'state')
    if not state then
      return 'NOPARENT'
    end
    if not sameCorrelation(pk, t) then
      return 'STALE'
    end
    parentStates[j] = state
  end

  local unique = tonumber(ARGV[r + 7])
  local held = false
  if unique > 0 and taken[unique] then
    local k = taken[unique]
    if ARGV[r + 10] == 'e' then
      return refuse(j, idOf(seqs[k]))
    end
    held = 'd:' .. idOf(seqs[k])
    stands[j] = stands[k]
  elseif unique > 0 then
    local holder = redis.call('GET', KEYS[unique])
    if holder and holder ~= ARGV[r + 8] then
      return 'STALE'
    end
    if holder then
      local hk = tonumber(ARGV[r + 9])
      local state = redis.call('HGET', KEYS[hk], 'state')
      if state and active[state] then
        if ARGV[r + 10] == 'e' then
          return refuse(j, holder)
        elseif ARGV[r + 10] == 'r' and ARGV[r] == '0' and state == '0' then
          held = 'r:' .. holder
        else
          held = 'd:' .. holder
        end
        local ck = 0
        local children = 0
        if t > 0 then
          ck = tonumber(ARGV[t + 4])
          children = tonumber(ARGV[t + 9])
        end
        stands[j] = { id = holder, jk = hk, ck = ck, children = children, outside = true }
      end
    end
  end
  decided[j] = held
  if held then
    outcomes[j] = held
  else
    creating = creating + 1
    local seq = current + creating
    local jk = first + 4 * (seq - base - 1)
    seqs[j] = seq
    local children = 0
    if x > 0 and ARGV[x + 12] ~= '0' then
      children = tonumber(ARGV[x + 12]) + seq - base - 1
    end
    stands[j] = { id = idOf(seq), jk = jk, ck = jk + 3, children = children }
    outcomes[j] = 'c:' .. idOf(seq)
    if unique > 0 then
      taken[unique] = j
    end
    if t > 0 and ARGV[t + 8] == 'm' then
      members = members + 1
    end
  end

  -- A chain step continues the job the step before it stands for, as the store read it.
  if t > 0 and ARGV[t + 1] ~= '' and ARGV[t + 1] ~= 'k' then
    local k = tonumber(ARGV[t + 1])
    if (decided[k] ~= false) ~= (ARGV[tail(tonumber(ARGV[11 + k])) + 7] == '1') then
      return 'STALE'
    end
    if stands[k].outside and not sameCorrelation(stands[k].jk, t) then
      return 'STALE'
    end
  end
end

-- The ids the store named keys for run out when other creates took sequence numbers meanwhile.
if current < base or current + creating > base + tonumber(ARGV[3]) then
  return 'STALE'
end

-- A missing counter starts where the store said. SET is allowed only with NX and PX, so SET NX with a PX of a hundred
-- years stands for a plain SET; INCR keeps the expiry.
if not stored and creating > 0 then
  redis.call('SET', KEYS[1], ARGV[11], 'NX', 'PX', '3155760000000')
end

local batch
local batchState
if x > 0 and ARGV[x + 5] == '1' then
  local sk = tonumber(ARGV[x + 7])
  local batchBase = tonumber(ARGV[x + 8])
  local batchCurrent = tonumber(redis.call('GET', KEYS[sk]) or '0')
  if batchCurrent < batchBase or batchCurrent + 1 > batchBase + tonumber(ARGV[x + 9]) then
    return 'STALE'
  end
  local seq = redis.call('INCR', KEYS[sk])
  local bk = tonumber(ARGV[x + 10]) + 3 * (seq - batchBase - 1)
  batchState = '0'
  if members == 0 then
    batchState = '1'
  end
  batch = { id = idOf(seq), bk = bk, mk = bk + 1, ck = bk + 2 }
  redis.call('HSET', KEYS[bk], 'seq', int(seq), 'name', ARGV[x + 6], 'state', batchState, 'created', now, 'members', int(members),
    'succeeded', '0', 'unfinished', int(members))
  if batchState == '1' then
    local fk = tonumber(ARGV[x + 11])
    redis.call('ZADD', KEYS[fk], now, batch.id)
  end
end

local registry = tonumber(ARGV[9])
if registry > 0 then
  redis.call('SADD', KEYS[registry], ARGV[10])
end

local results = {}
local channels = {}
local seen = {}
for j = 1, count do
  local r = tonumber(ARGV[11 + j])
  local t = 0
  if x > 0 then
    t = tail(r)
  end
  if decided[j] then
    if string.sub(decided[j], 1, 2) == 'r:' then
      local hk = tonumber(ARGV[r + 9])
      local due = tonumber(ARGV[r + 3])
      redis.call('HSET', KEYS[hk], 'scheduled', ARGV[r + 6])
      redis.call('ZADD', KEYS[due], ARGV[r + 6], string.sub(decided[j], 3))
    end
    results[j] = decided[j]
  else
    local seq = redis.call('INCR', KEYS[1])
    local id = string.format('%019d', seq) .. ARGV[6]
    local score = int(seq)
    local jk = first + 4 * (seq - base - 1)
    local hk = jk + 1
    local ek = jk + 2
    local state = ARGV[r]
    local reason
    if state == 'p' then
      local parent = parentStates[j]
      local condition = ARGV[t]
      if parent == '3' then
        if condition == '1' then
          state, reason = '6', '2:17'
        else
          state, reason = '1', '2:19'
        end
      elseif parent == '5' and condition ~= '0' then
        state, reason = '1', '2:20'
      elseif parent == '6' then
        state, reason = '6', '2:18'
      else
        state = '7'
      end
    elseif state == 'b' then
      if members > 0 then
        state = '7'
      else
        state, reason = '1', '2:22'
      end
    end
    create.store(r, jk, ek, id, score, state)

    -- What it continues, or the batch it belongs to.
    local awaited
    if t > 0 then
      if ARGV[t] ~= '' then
        redis.call('HSET', KEYS[jk], 'condition', ARGV[t])
      end
      if ARGV[t + 1] == 'k' then
        awaited = tonumber(ARGV[t + 3])
      elseif ARGV[t + 1] ~= '' then
        local parent = stands[tonumber(ARGV[t + 1])]
        local children = parent.children
        redis.call('HSET', KEYS[jk], 'parent', parent.id)
        redis.call('ZADD', KEYS[children], score, id)
        redis.call('SADD', KEYS[ek], 'job:' .. parent.id .. ':children')
        awaited = parent.ck
      end
      if ARGV[t + 8] ~= '' then
        redis.call('HSET', KEYS[jk], 'batch', batch.id)
        if ARGV[t + 8] == 'm' then
          local mk = batch.mk
          redis.call('ZADD', KEYS[mk], score, id)
        else
          awaited = batch.ck
        end
      end
    end

    local place = tonumber(ARGV[r + 3])
    local sk = tonumber(ARGV[r + 2])
    if state == '7' then
      sk = tonumber(ARGV[x])
    elseif state == '6' then
      sk = tonumber(ARGV[x + 1])
    end
    redis.call('ZADD', KEYS[sk], score, id)
    if ARGV[r + 6] ~= '' then
      redis.call('HSET', KEYS[jk], 'scheduled', ARGV[r + 6])
    end
    if state == '1' then
      create.enqueue(r, jk, id)
      if not seen[ARGV[r + 12]] then
        seen[ARGV[r + 12]] = true
        channels[#channels + 1] = ARGV[r + 12]
      end
    elseif state == '0' then
      redis.call('ZADD', KEYS[place], ARGV[r + 6], id)
    elseif state == '7' then
      redis.call('ZADD', KEYS[awaited], score, id)
    else
      local fk = tonumber(ARGV[x + 2])
      redis.call('ZADD', KEYS[fk], now, id)
    end
    local unique = tonumber(ARGV[r + 7])
    if unique > 0 and state ~= '6' then
      -- A key a finished or deleted job left behind is free; the key lives as long as its job holds it.
      -- SET is allowed only with NX and PX, so DEL then SET NX with a PX of a hundred years stands for a plain SET.
      redis.call('DEL', KEYS[unique])
      redis.call('SET', KEYS[unique], id, 'NX', 'PX', '3155760000000')
    end
    if reason then
      redis.call('RPUSH', KEYS[hk], '1:' .. state .. '~' .. ARGV[x + 4] .. reason .. '~~~~')
    else
      redis.call('RPUSH', KEYS[hk], '1:' .. state .. ARGV[r + 11] .. '~')
    end
    if state == '6' then
      redis.call('EXPIRE', KEYS[jk], ARGV[x + 3])
      redis.call('EXPIRE', KEYS[hk], ARGV[x + 3])
    end
    results[j] = 'c' .. state .. ':' .. id
  end
end

if #channels > 0 then
  redis.call('PUBLISH', ARGV[7], '1')
  for c = 1, #channels do
    redis.call('PUBLISH', channels[c], '1')
  end
end

if batch then
  results[#results + 1] = batch.id
  results[#results + 1] = batchState
end

return results
