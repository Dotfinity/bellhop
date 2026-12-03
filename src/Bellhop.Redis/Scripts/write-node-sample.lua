-- Stores a node sample's record unless the namespace holds a sample of its node and time, which name it.
-- KEYS[1] the namespace's node samples, KEYS[2] its samples by when they were taken.
-- ARGV[1] the call's time; ARGV[2] the sample's name, its time and node; ARGV[3] its time, the node's, as the score;
-- ARGV[4] its record.
-- Returns 1 when the sample was stored, 0 when the namespace held one of its node and time and nothing changed.

if redis.call('HGET', KEYS[1], ARGV[2]) then
  return 0
end

redis.call('HSET', KEYS[1], ARGV[2], ARGV[4])
redis.call('ZADD', KEYS[2], ARGV[3], ARGV[2])
return 1
