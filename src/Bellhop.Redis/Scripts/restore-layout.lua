-- Records the key-layout version again after a reset erased the store hash, by a worker node whose reconciliation just
-- started: no later write records it, and every node would report the store's schema as version 0 until a start
-- migrated it. Only a missing version is written: a present one, older or newer than the node's, is left for a
-- migration to judge. The baseline has no HSETNX, so the script reads first.
-- KEYS[1] the store hash.
-- ARGV[1] the call's time; ARGV[2] the layout version the node expects.
-- Returns the version the store hash holds afterwards.

local stored = redis.call('HGET', KEYS[1], 'layout')
if stored then
  return stored
end

redis.call('HSET', KEYS[1], 'layout', ARGV[2])
return ARGV[2]
