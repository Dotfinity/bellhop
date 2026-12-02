-- Records the rules the holder of the notification lease publishes, in place of every rule published before, while the
-- token holds the lease unexpired (Parts/notify.lua).
-- KEYS[1] to KEYS[14] as Parts/notify.lua lays them out.
-- ARGV[1] the call's time; ARGV[2] the token; ARGV[3] the rules, packed; ARGV[4] the number of rules, then each name.
-- Returns 1 when the rules were recorded, 0 when the token does not hold the lease.

local node = notify.holder(ARGV[2])
if not node then
  return 0
end

redis.call('DEL', KEYS[14])
redis.call('HSET', KEYS[14], 'node', node, 'at', ARGV[1], 'rules', ARGV[3])
for i = 1, tonumber(ARGV[4]) do
  redis.call('HSET', KEYS[14], 'name:' .. ARGV[4 + i], '1')
end
return 1
