-- Cancels a job for an application or operator: a Scheduled, Enqueued, Failed, Awaiting or Unroutable job becomes
-- Cancelled at once and leaves every structure of its state; a Processing job keeps running with its cancellation
-- recorded as requested; a finished job is left as it is.
-- KEYS[1] the job's hash, KEYS[2] its history, KEYS[3] the scheduled set, KEYS[4] the retry set, KEYS[5] its ready list,
-- KEYS[6] its queue's priorities, KEYS[7] the enqueued set, KEYS[8] the Unroutable set of its name, KEYS[9] to KEYS[13]
-- the Scheduled, Enqueued, Failed, Awaiting and Unroutable indexes, KEYS[14] the Cancelled index, KEYS[15] the finished
-- set of Cancelled jobs, KEYS[16] the cancel-requested set, KEYS[17] its result, KEYS[18] its log, KEYS[19] its unique
-- key when ARGV[6] is '1'.
-- ARGV[1] the call's time; ARGV[2] the id; ARGV[3] the end of the Cancelled transition, after the state it came from;
-- ARGV[4] the retention of Cancelled jobs in whole seconds; ARGV[5] the job's priority; ARGV[6] '1' when the job has a
-- unique key.
-- Returns nil when there is no such job; otherwise {the state it was in, 1 when the call changed it or 0, its fields
-- and values as the call left it, the jobs the cancellation resolved as {id, fields and values}}.

local now = ARGV[1]
local id = ARGV[2]
local fields = redis.call('HMGET', KEYS[1], 'state', 'seq', 'cancel', 'batch', 'condition')
local state = fields[1]
if not state then
  return nil
end

local resolved = {}
if state == '2' then
  if fields[3] == '1' then
    return { state, 0, redis.call('HGETALL', KEYS[1]), resolved }
  end
  redis.call('HSET', KEYS[1], 'cancel', '1')
  redis.call('ZADD', KEYS[16], fields[2], id)
  return { state, 1, redis.call('HGETALL', KEYS[1]), resolved }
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
  redis.call('ZREM', KEYS[12], id)
elseif state == '8' then
  redis.call('ZREM', KEYS[8], id)
  redis.call('ZREM', KEYS[13], id)
else
  return { state, 0, redis.call('HGETALL', KEYS[1]), resolved }
end

redis.call('HSET', KEYS[1], 'state', '6', 'changed', now)
redis.call('ZADD', KEYS[14], fields[2], id)
redis.call('ZADD', KEYS[15], now, id)
redis.call('RPUSH', KEYS[2], '1:6' .. '1:' .. state .. ARGV[3] .. '~')
if ARGV[6] == '1' and redis.call('GET', KEYS[19]) == id then
  redis.call('DEL', KEYS[19])
end
-- A batch member stays while its batch is open or completed: the batch's removal removes it.
if not (fields[4] and not fields[5]) then
  redis.call('EXPIRE', KEYS[1], ARGV[4])
  redis.call('EXPIRE', KEYS[2], ARGV[4])
  redis.call('EXPIRE', KEYS[17], ARGV[4])
  redis.call('EXPIRE', KEYS[18], ARGV[4])
end

return { state, 1, redis.call('HGETALL', KEYS[1]), resolved }
