-- Records a dashboard launch under the namespace's next launch id, then removes its launches other than the newest it
-- keeps, by their order rather than by their ids, in one step.
-- KEYS[1] the namespace's launch counter, KEYS[2] its launches.
-- ARGV[1] the call's time; ARGV[2] the launch's record, without its id; ARGV[3] how many launches to keep, 1 to 10000.
-- Returns the launch's id.

local function int(n)
  return string.format('%.0f', n)
end

local id = redis.call('INCR', KEYS[1])
redis.call('ZADD', KEYS[2], int(id), int(id) .. ':' .. ARGV[2])
-- The newest launch past those kept, if any: it and every older one go.
local past = redis.call('ZRANGE', KEYS[2], '+inf', '-inf', 'BYSCORE', 'REV', 'LIMIT', ARGV[3], 1, 'WITHSCORES')
if past[2] then
  redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', past[2])
end
return int(id)
