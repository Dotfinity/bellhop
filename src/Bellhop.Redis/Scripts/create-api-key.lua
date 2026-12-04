-- Stores a dashboard API key's record, Active, unless the namespace holds a key with its name or its key hash, in any
-- state.
-- KEYS[1] the namespace's API key records, KEYS[2] its API key names, KEYS[3] its Active keys that expire, KEYS[4] its
-- API key names in byte order, KEYS[5] the names in byte order of its keys created on the key's dashboard.
-- ARGV[1] the call's time; ARGV[2] the key hash; ARGV[3] the name; ARGV[4] the record, Active; ARGV[5] the expiry, as
-- the record holds it, or '' for a key that never expires.
-- Returns 1 when the key was stored, 0 when the name or the hash is taken and nothing changed.

if redis.call('HGET', KEYS[2], ARGV[3]) or redis.call('HGET', KEYS[1], ARGV[2]) then
  return 0
end

redis.call('HSET', KEYS[1], ARGV[2], ARGV[4])
redis.call('HSET', KEYS[2], ARGV[3], ARGV[2])
redis.call('ZADD', KEYS[4], 0, ARGV[3])
redis.call('ZADD', KEYS[5], 0, ARGV[3])
if ARGV[5] ~= '' then
  redis.call('ZADD', KEYS[3], ARGV[5], ARGV[2])
end

return 1
