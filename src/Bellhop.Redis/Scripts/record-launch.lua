-- Records a dashboard launch under the namespace's next launch id, then removes its launches other than the newest it
-- keeps, in one step. Ids come from the counter alone and every one is recorded here, so the namespace's launches hold
-- consecutive ids, and the newest ones kept are exactly those scored above the new id less the count kept.
-- KEYS[1] the namespace's launch counter, KEYS[2] its launches.
-- ARGV[1] the call's time; ARGV[2] the launch's record, without its id; ARGV[3] how many launches to keep, 1 to 10000.
-- Returns the launch's id.

local function int(n)
  return string.format('%.0f', n)
end

local id = redis.call('INCR', KEYS[1])
redis.call('ZADD', KEYS[2], int(id), int(id) .. ':' .. ARGV[2])
redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', int(id - tonumber(ARGV[3])))
return int(id)
