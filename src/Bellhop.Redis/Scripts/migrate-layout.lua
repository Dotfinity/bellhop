-- Records the next key-layout version, while the caller still holds the migration lock.
-- KEYS[1] the store hash, KEYS[2] the migration lock.
-- ARGV[1] the store call's time, ARGV[2] the caller's lock token, ARGV[3] the version migrated from,
-- ARGV[4] the version migrated to.
-- Returns the version now stored: ARGV[4], or the stored version when it was not ARGV[3], which only a change made
-- by hand while the lock was held can cause.

-- The lock expires: a node that held it past its expiry may have been overtaken by another, so it writes nothing.
if redis.call('GET', KEYS[2]) ~= ARGV[2] then
  return redis.error_reply('LOCKLOST the migration lock expired or was taken over before this migration was recorded')
end

local stored = redis.call('HGET', KEYS[1], 'layout')
if not stored then
  stored = '0'
end

if stored ~= ARGV[3] then
  return stored
end

redis.call('HSET', KEYS[1], 'layout', ARGV[4])
return ARGV[4]
