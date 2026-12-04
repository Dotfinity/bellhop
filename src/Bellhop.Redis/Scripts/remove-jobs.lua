-- Removes jobs whole, with every key of them and their place in every structure and index, cancelling their awaiting
-- continuations with reason ParentRemoved, and those below with ParentCancelled (Parts/resolve.lua), and moving the
-- batch of a member it removes. Three modes: 'delete' removes one job in any state but Processing; 'expired' removes
-- the finished jobs whose retention has passed and whose batch does not keep them, and trims what a job whose hash has
-- expired left in the indexes; 'batch' removes a finished batch with its members once every member's retention has
-- passed, cancelling its awaiting batch continuations with reason BatchRemoved.
-- KEYS: at the positions the arguments give.
-- ARGV[1] the call's time; ARGV[2] the mode; ARGV[3] the ARGV position of the resolution block; ARGV[4] to ARGV[19] the
-- KEYS positions of the scheduled, retry, enqueued and cancel-requested sets, the indexes of the nine states in the
-- order of their values, and the finished sets of Succeeded, DeadLettered and Cancelled jobs; ARGV[20] to ARGV[22] for
-- 'expired' and 'batch', the times before which a job must have become Succeeded, DeadLettered or Cancelled for its
-- retention to have passed; ARGV[23] for 'batch', the batch's number in the resolution block; ARGV[24] the number of
-- jobs; ARGV[24 + j] the ARGV position r of job j's record.
-- A record: r the id; r+1 to r+10 the KEYS positions of the job's hash, history, entries set, log, result and
-- continuations, its ready list, its queue's priorities, the Unroutable set of its name and its unique key, each of the
-- last four '0' when the store did not read it; r+11 its priority; r+12 and r+13 its numbers among the resolution
-- block's parents and batches ('0' when it is no member of a stored batch, and always in 'batch'); r+14 the KEYS position
-- of the set of awaiting continuations that lists it, or '0'; r+15 and r+16 the KEYS positions of the namespace's sets of
-- the jobs waiting for its concurrency key and for its rate-limit key ('0' for a key it lacks, or that the store did not
-- read); r+17 the number n of its entries the store read, then each entry as its entries set records it, then the member
-- it is in that entry's set (the id, or a run's lease token), then the KEYS position of that set; then the number m of
-- those entries that are of the tag index, the KEYS position of the namespace's tags ('0' when m is 0), and for each
-- such entry the KEYS position of its set and its tag, which leaves the namespace's tags once its set is empty.
-- Returns 'STALE', having changed nothing, when an entries set, the members of the batch, or the continuations or
-- batches the store read have changed. 'delete' returns nil when there is no such job, otherwise {'DELETED' or
-- 'PROCESSING', its fields and values as the call found them, the jobs and batches the removal resolved}. 'expired'
-- returns {the jobs removed as {id, fields and values as found}, the jobs and batches resolved, the number of jobs whose
-- hash had expired and whose entries it trimmed}. 'batch' returns 'KEPT' when the batch is gone, open, or holds a member
-- whose retention has not passed, otherwise {'REMOVED', the batch's fields and values, its members as {id, fields and
-- values}, the jobs resolved}.

local mode = ARGV[2]
local scheduled = tonumber(ARGV[4])
local retry = tonumber(ARGV[5])
local enqueued = tonumber(ARGV[6])
local requested = tonumber(ARGV[7])
local finished = { ['3'] = tonumber(ARGV[17]), ['5'] = tonumber(ARGV[18]), ['6'] = tonumber(ARGV[19]) }
local before = { ['3'] = ARGV[20], ['5'] = ARGV[21], ['6'] = ARGV[22] }
local count = tonumber(ARGV[24])

resolve.read(tonumber(ARGV[3]))

-- Whether the job's entries set still holds exactly the entries the store read.
local function entriesHold(r)
  local ek = tonumber(ARGV[r + 3])
  local n = tonumber(ARGV[r + 17])
  if #redis.call('SMEMBERS', KEYS[ek]) ~= n then
    return false
  end
  for e = 1, n do
    if redis.call('SISMEMBER', KEYS[ek], ARGV[r + 17 + e]) == 0 then
      return false
    end
  end
  return true
end

-- Whether a finished job's retention has passed: it is in a finished state since before that state's time.
local function expired(fields)
  local state = fields[1]
  return finished[state] ~= nil and tonumber(fields[2]) < tonumber(before[state])
end

local function remove(r, state)
  local id = ARGV[r]
  local jk = tonumber(ARGV[r + 1])
  local hk = tonumber(ARGV[r + 2])
  local ek = tonumber(ARGV[r + 3])
  local gk = tonumber(ARGV[r + 4])
  local sk = tonumber(ARGV[r + 5])
  local ck = tonumber(ARGV[r + 6])
  local rk = tonumber(ARGV[r + 7])
  local pk = tonumber(ARGV[r + 8])
  local nk = tonumber(ARGV[r + 9])
  local uk = tonumber(ARGV[r + 10])
  local ak = tonumber(ARGV[r + 14])
  local wc = tonumber(ARGV[r + 15])
  local wr = tonumber(ARGV[r + 16])
  local n = tonumber(ARGV[r + 17])
  for e = 1, n do
    local ik = tonumber(ARGV[r + 17 + 2 * n + e])
    redis.call('ZREM', KEYS[ik], ARGV[r + 17 + n + e])
  end
  local t = r + 18 + 3 * n
  local tk = tonumber(ARGV[t + 1])
  for e = 1, tonumber(ARGV[t]) do
    local tagged = tonumber(ARGV[t + 2 * e])
    if redis.call('ZCARD', KEYS[tagged]) == 0 then
      redis.call('ZREM', KEYS[tk], ARGV[t + 2 * e + 1])
    end
  end
  if state == '1' and rk > 0 then
    redis.call('LREM', KEYS[rk], 1, id)
    if redis.call('LLEN', KEYS[rk]) == 0 then
      redis.call('ZREM', KEYS[pk], ARGV[r + 11])
    end
  end
  if wc > 0 then
    redis.call('ZREM', KEYS[wc], id)
  end
  if wr > 0 then
    redis.call('ZREM', KEYS[wr], id)
  end
  for a = 4, 19 do
    local k = tonumber(ARGV[a])
    redis.call('ZREM', KEYS[k], id)
  end
  if nk > 0 then
    redis.call('ZREM', KEYS[nk], id)
  end
  if uk > 0 and redis.call('GET', KEYS[uk]) == id then
    redis.call('DEL', KEYS[uk])
  end
  if ak > 0 then
    redis.call('ZREM', KEYS[ak], id)
  end
  resolve.settle(tonumber(ARGV[r + 12]), 'gone')
  local b = tonumber(ARGV[r + 13])
  if b > 0 then
    local mk = resolve.batches[b].mk
    local from = 'u'
    if state == '3' then
      from = '3'
    elseif finished[state] then
      from = 'x'
    end
    redis.call('ZREM', KEYS[mk], id)
    resolve.member(b, from, 'gone')
  end
  redis.call('DEL', KEYS[jk], KEYS[hk], KEYS[ek], KEYS[gk], KEYS[sk], KEYS[ck])
end

if not resolve.verify() then
  return 'STALE'
end
for j = 1, count do
  if not entriesHold(tonumber(ARGV[24 + j])) then
    return 'STALE'
  end
end

if mode == 'delete' then
  local r = tonumber(ARGV[25])
  local jk = tonumber(ARGV[r + 1])
  local all = redis.call('HGETALL', KEYS[jk])
  if #all == 0 then
    return nil
  end
  local state = redis.call('HGET', KEYS[jk], 'state')
  if state == '2' then
    return { 'PROCESSING', all, resolve.reply() }
  end
  remove(r, state)
  resolve.publish()
  return { 'DELETED', all, resolve.reply() }
end

if mode == 'expired' then
  local removed = {}
  local trimmed = 0
  for j = 1, count do
    local r = tonumber(ARGV[24 + j])
    local jk = tonumber(ARGV[r + 1])
    local fields = redis.call('HMGET', KEYS[jk], 'state', 'changed')
    local b = tonumber(ARGV[r + 13])
    if not fields[1] then
      remove(r, nil)
      trimmed = trimmed + 1
    elseif expired(fields) and not (b > 0 and resolve.keeps(b)) then
      removed[#removed + 1] = { ARGV[r], redis.call('HGETALL', KEYS[jk]) }
      remove(r, fields[1])
    end
  end
  resolve.publish()
  return { removed, resolve.reply(), trimmed }
end

-- 'batch'
local b = tonumber(ARGV[23])
local batch = resolve.batches[b]
local bk = batch.bk
local mk = batch.mk
local state = redis.call('HGET', KEYS[bk], 'state')
if redis.call('ZCARD', KEYS[mk]) ~= count then
  return 'STALE'
end
for j = 1, count do
  if not redis.call('ZSCORE', KEYS[mk], ARGV[tonumber(ARGV[24 + j])]) then
    return 'STALE'
  end
end
if not state or state == '0' then
  return 'KEPT'
end
for j = 1, count do
  local r = tonumber(ARGV[24 + j])
  local jk = tonumber(ARGV[r + 1])
  local fields = redis.call('HMGET', KEYS[jk], 'state', 'changed')
  if fields[1] and not expired(fields) then
    return 'KEPT'
  end
end

local found = redis.call('HGETALL', KEYS[bk])
local members = {}
for j = 1, count do
  local r = tonumber(ARGV[24 + j])
  local jk = tonumber(ARGV[r + 1])
  local all = redis.call('HGETALL', KEYS[jk])
  local memberState = redis.call('HGET', KEYS[jk], 'state')
  if #all > 0 then
    members[#members + 1] = { ARGV[r], all }
  end
  remove(r, memberState)
end
resolve.removeBatch(b)
resolve.publish()

return { 'REMOVED', found, members, resolve.reply() }
