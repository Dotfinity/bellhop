-- Cancels a job for an application or operator: a Scheduled, Enqueued, Failed, Awaiting or Unroutable job becomes
-- Cancelled at once, leaves every structure of its state, resolves its awaiting continuations and moves its batch
-- (Parts/resolve.lua); a Processing job keeps running with its cancellation recorded as requested; a finished job is
-- left as it is.
-- KEYS[1] the job's hash, KEYS[2] its history, KEYS[3] the scheduled set, KEYS[4] the retry set, KEYS[5] its ready list,
-- KEYS[6] its queue's priorities, KEYS[7] the enqueued set, KEYS[8] the Unroutable set of its name, KEYS[9] to KEYS[13]
-- the Scheduled, Enqueued, Failed, Awaiting and Unroutable indexes, KEYS[14] the Cancelled index, KEYS[15] the finished
-- set of Cancelled jobs, KEYS[16] the cancel-requested set, KEYS[17] its result, KEYS[18] its log; every other key at
-- the position the arguments give.
-- ARGV[1] the call's time; ARGV[2] the id; ARGV[3] the end of the Cancelled transition, after the state it came from;
-- ARGV[4] the retention of Cancelled jobs in whole seconds; ARGV[5] the job's priority; ARGV[6] the KEYS position of its
-- unique key, or '0'; ARGV[7] the ARGV position of the resolution block; ARGV[8] and ARGV[9] the job's numbers among the
-- block's parents and batches ('0' when it is no member of a stored batch); ARGV[10] the KEYS position of the set of
-- awaiting continuations that lists it, its parent's or its batch's, or '0' when it continues nothing.
-- Returns nil when there is no such job; 'STALE', having changed nothing, when the continuations or batches the store
-- read have changed; otherwise {the state it was in, 1 when the call changed it or 0, its fields and values as the call
-- left it, the jobs and batches the cancellation resolved}.

local now = ARGV[1]
local id = ARGV[2]
local fields = redis.call('HMGET', KEYS[1], 'state', 'seq', 'cancel')
local state = fields[1]
if not state then
  return nil
end

resolve.read(tonumber(ARGV[7]))
if not resolve.verify() then
  return 'STALE'
end

if state == '2' then
  if fields[3] == '1' then
    return { state, 0, redis.call('HGETALL', KEYS[1]), resolve.reply() }
  end
  redis.call('HSET', KEYS[1], 'cancel', '1')
  redis.call('ZADD', KEYS[16], fields[2], id)
  return { state, 1, redis.call('HGETALL', KEYS[1]), resolve.reply() }
end

if state == '0' then
  redis.call('ZREM', KEYS[3], id)
  redis.call('ZREM', KEYS[9], id)
elseif state == '1' then
  redis.call('LREM', KEYS[5], 1, id)
  if redis.call('LLEN', KEYS[5]) == 0 then
    redis.call('ZREM', KEYS[6], ARGV[5])
  end
  redis.call('ZREM', KEYS[7], id)
  redis.call('ZREM', KEYS[10], id)
elseif state == '4' then
  redis.call('ZREM', KEYS[4], id)
  redis.call('ZREM', KEYS[11], id)
  redis.call('HDEL', KEYS[1], 'retry')
elseif state == '7' then
  local ak = tonumber(ARGV[10])
  redis.call('ZREM', KEYS[12], id)
  if ak > 0 then
    redis.call('ZREM', KEYS[ak], id)
  end
elseif state == '8' then
  redis.call('ZREM', KEYS[8], id)
  redis.call('ZREM', KEYS[13], id)
else
  return { state, 0, redis.call('HGETALL', KEYS[1]), resolve.reply() }
end

redis.call('HSET', KEYS[1], 'state', '6', 'changed', now)
redis.call('ZADD', KEYS[14], fields[2], id)
redis.call('ZADD', KEYS[15], now, id)
redis.call('RPUSH', KEYS[2], '1:6' .. '1:' .. state .. ARGV[3] .. '~')
local uk = tonumber(ARGV[6])
if uk > 0 and redis.call('GET', KEYS[uk]) == id then
  redis.call('DEL', KEYS[uk])
end
resolve.settle(tonumber(ARGV[8]), '6')
local b = tonumber(ARGV[9])
if b > 0 then
  resolve.member(b, 'u', 'x')
end
-- A member stays while its batch is open or completed: the batch's removal removes it.
if not (b > 0 and resolve.keeps(b)) then
  redis.call('EXPIRE', KEYS[1], ARGV[4])
  redis.call('EXPIRE', KEYS[2], ARGV[4])
  redis.call('EXPIRE', KEYS[17], ARGV[4])
  redis.call('EXPIRE', KEYS[18], ARGV[4])
end
resolve.publish()

return { state, 1, redis.call('HGETALL', KEYS[1]), resolve.reply() }
