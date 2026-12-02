-- Records that a node stopped cleanly, at the call's time, when the store has a record of it; its next heartbeat
-- clears it.
-- KEYS[1] the node's hash.
-- ARGV[1] the call's time.
-- Returns 1 when the node has a record, 0 otherwise.

if not redis.call('HGET', KEYS[1], 'heartbeat') then
  return 0
end

redis.call('HSET', KEYS[1], 'stopped', ARGV[1])
return 1
