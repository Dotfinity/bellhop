-- Requeues a finished job for an application or operator: a Succeeded, DeadLettered or Cancelled job, or only one in
-- the required state, becomes Enqueued under the same id, behind the jobs of its priority, with its attempt number at
-- zero, no cancellation request, no retry time and no result, unless another active job holds its unique key. Its keys
-- that had an expiry are written anew without one. A member counts as unfinished in its batch again, and an
-- occurrence's job holds later occurrences back again (Parts/outcome.lua).
-- KEYS[1] the job's hash, KEYS[2] its history, KEYS[3] its result, KEYS[4] its log, KEYS[5] its ready list, KEYS[6] its
-- queue's priorities, KEYS[7] the enqueued set, KEYS[8] the Enqueued index, KEYS[9] to KEYS[11] the Succeeded,
-- DeadLettered and Cancelled indexes, KEYS[12] to KEYS[14] the finished sets of those states, KEYS[15] its unique key and
-- KEYS[16] the hash of the holder the store read, when it has a key.
-- ARGV[1] the call's time; ARGV[2] the id; ARGV[3] the required state, or ''; ARGV[4] the end of the Requeued
-- transition, after the state it came from; ARGV[5] the priority; ARGV[6] '1' when the job has a unique key; ARGV[7]
-- the holder of the key the store read, or ''; ARGV[8] the queue's wake channel; ARGV[9] the namespace's; ARGV[10] the
-- KEYS position of the hash of the batch the job is a member of, or '0'; ARGV[11] and ARGV[12] the KEYS positions of
-- its recurring job's occurrences hash and active set, or '0' twice for a job of no occurrence; ARGV[13] and ARGV[14]
-- the KEYS positions of the namespace's sets of the jobs waiting for its concurrency key and for its rate-limit key, '0'
-- for a key it lacks.
-- Returns nil when there is no such job; 'STALE' when the key's holder changed since the store read it; otherwise
-- {'REQUEUED', 'REFUSED' or 'HELD', the state it was in, its fields and values as the call left it, the holder's id for
-- 'HELD'}.

local function int(n)
  return string.format('%.0f', n)
end

-- Every key the script writes anew is the job's own, so these loops are bounded by the job's size, not the store's.
local function withoutExpiryHash(key)
  if redis.call('PTTL', KEYS[key]) > 0 then
    local all = redis.call('HGETALL', KEYS[key])
    redis.call('DEL', KEYS[key])
    for i = 1, #all, 2 do
      redis.call('HSET', KEYS[key], all[i], all[i + 1])
    end
  end
end

local function withoutExpiryList(key)
  if redis.call('PTTL', KEYS[key]) > 0 then
    local all = redis.call('LRANGE', KEYS[key], 0, -1)
    redis.call('DEL', KEYS[key])
    for i = 1, #all do
      redis.call('RPUSH', KEYS[key], all[i])
    end
  end
end

local now = ARGV[1]
local id = ARGV[2]
local fields = redis.call('HMGET', KEYS[1], 'state', 'seq')
local state = fields[1]
if not state then
  return nil
end

local stateKeys = { ['3'] = 9, ['5'] = 10, ['6'] = 11 }
local finishedKeys = { ['3'] = 12, ['5'] = 13, ['6'] = 14 }
if not stateKeys[state] or (ARGV[3] ~= '' and state ~= ARGV[3]) then
  return { 'REFUSED', state, redis.call('HGETALL', KEYS[1]) }
end

local active = { ['0'] = true, ['1'] = true, ['2'] = true, ['4'] = true, ['7'] = true, ['8'] = true }
if ARGV[6] == '1' then
  local holder = redis.call('GET', KEYS[15])
  if holder and holder ~= id then
    if holder ~= ARGV[7] then
      return 'STALE'
    end
    if active[redis.call('HGET', KEYS[16], 'state')] then
      return { 'HELD', state, redis.call('HGETALL', KEYS[1]), holder }
    end
  end
end

withoutExpiryHash(1)
withoutExpiryList(2)
withoutExpiryList(4)
redis.call('DEL', KEYS[3])

redis.call('HSET', KEYS[1], 'state', '1', 'attempt', '0', 'enqueued', now, 'changed', now)
redis.call('HDEL', KEYS[1], 'cancel', 'retry')
local sk = stateKeys[state]
local fk = finishedKeys[state]
redis.call('ZREM', KEYS[sk], id)
redis.call('ZREM', KEYS[fk], id)
redis.call('ZADD', KEYS[8], fields[2], id)
redis.call('RPUSH', KEYS[5], id)
redis.call('ZADD', KEYS[6], int(-tonumber(ARGV[5])), ARGV[5])
redis.call('ZADD', KEYS[7], now, id)
local wc = tonumber(ARGV[13])
local wr = tonumber(ARGV[14])
if wc > 0 then
  redis.call('ZADD', KEYS[wc], now, id)
end
if wr > 0 then
  redis.call('ZADD', KEYS[wr], now, id)
end
if ARGV[6] == '1' then
  -- SET is allowed only with NX and PX, so DEL then SET NX with a PX of a hundred years stands for a plain SET.
  redis.call('DEL', KEYS[15])
  redis.call('SET', KEYS[15], id, 'NX', 'PX', '3155760000000')
end
redis.call('RPUSH', KEYS[2], '1:1' .. '1:' .. state .. ARGV[4] .. '~')
local bk = tonumber(ARGV[10])
if bk > 0 and redis.call('HGET', KEYS[bk], 'state') then
  redis.call('HINCRBY', KEYS[bk], 'unfinished', 1)
  if state == '3' then
    redis.call('HINCRBY', KEYS[bk], 'succeeded', -1)
  end
end
outcome.reopen(1, tonumber(ARGV[11]), tonumber(ARGV[12]))
redis.call('PUBLISH', ARGV[9], '1')
redis.call('PUBLISH', ARGV[8], '1')

return { 'REQUEUED', state, redis.call('HGETALL', KEYS[1]) }
