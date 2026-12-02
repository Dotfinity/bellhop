-- Releases the migration lock, only when the caller still holds it: a lock that expired may be another node's now.
-- KEYS[1] the migration lock.
-- ARGV[1] the store call's time, ARGV[2] the caller's lock token.
-- Returns 1 when the lock was released, 0 when the caller no longer held it.

if redis.call('GET', KEYS[1]) == ARGV[2] then
  return redis.call('DEL', KEYS[1])
end

return 0
