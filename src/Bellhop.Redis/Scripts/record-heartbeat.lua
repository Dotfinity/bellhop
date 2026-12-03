-- Records a worker node's heartbeat at the call's time, with the names and recurring jobs it reports, and removes the
-- registrations of the namespace's nodes whose last heartbeat is older than StaleNodeAge, by the server's clock, at most
-- the count given, from the registry and from its names in byte order alike. The node's record and its place among the
-- heartbeats are kept a day longer, for what reads a node after it was let go.
-- A store's first heartbeat also records its namespace in the store-wide register of namespaces, which the alert rules
-- read, in the same step: so the script spans store-wide keys.
-- KEYS[1] the node registry, KEYS[2] the node heartbeats, KEYS[3] the node's hash, KEYS[4] the registry's names in byte
-- order; KEYS[5] the register of namespaces, only when ARGV[8] names a namespace.
-- ARGV[1] the call's time; ARGV[2] the node; ARGV[3] its job names, packed; ARGV[4] its recurring jobs, packed as name
-- and hash pairs; ARGV[5] the oldest heartbeat a registration keeps; ARGV[6] how long the node's hash is kept, in whole
-- seconds; ARGV[7] the oldest heartbeat the heartbeats keep; ARGV[8] the namespace to record in the register, or '' when
-- the store recorded it already; ARGV[9] the most registrations to let go.
-- Returns 1.

redis.call('ZADD', KEYS[1], ARGV[1], ARGV[2])
redis.call('ZADD', KEYS[4], 0, ARGV[2])
local stale = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', '(' .. ARGV[5], 'LIMIT', 0, tonumber(ARGV[9]))
for _, node in ipairs(stale) do
  redis.call('ZREM', KEYS[1], node)
  redis.call('ZREM', KEYS[4], node)
end
redis.call('ZADD', KEYS[2], ARGV[1], ARGV[2])
redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', '(' .. ARGV[7])
redis.call('HSET', KEYS[3], 'heartbeat', ARGV[1], 'names', ARGV[3], 'recurring', ARGV[4])
redis.call('HDEL', KEYS[3], 'stopped')
redis.call('EXPIRE', KEYS[3], ARGV[6])
if ARGV[8] ~= '' then
  redis.call('SADD', KEYS[5], ARGV[8])
end
return 1
