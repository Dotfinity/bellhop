-- Removes the namespace's oldest node samples taken before a time, up to a count, in one step: of removals at once each
-- removes samples the others did not.
-- KEYS[1] the namespace's node samples, KEYS[2] its samples by when they were taken, KEYS[3] its nodes by when their
-- latest sample was taken, of which it also removes up to the count whose latest sample was taken before the time.
-- ARGV[1] the call's time; ARGV[2] the time, the nodes', the samples removed were taken before; ARGV[3] the most to
-- remove, at most 500.
-- Returns how many samples it removed.

local old = redis.call('ZRANGEBYSCORE', KEYS[2], '-inf', '(' .. ARGV[2], 'LIMIT', 0, ARGV[3])
for i = 1, #old do
  redis.call('HDEL', KEYS[1], old[i])
  redis.call('ZREM', KEYS[2], old[i])
end

local gone = redis.call('ZRANGEBYSCORE', KEYS[3], '-inf', '(' .. ARGV[2], 'LIMIT', 0, ARGV[3])
for i = 1, #gone do
  redis.call('ZREM', KEYS[3], gone[i])
end

return #old
