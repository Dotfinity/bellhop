-- Removes the node samples the store read among the namespace's oldest taken before a time, in one step, each from the
-- records, the samples by time and its node's samples: of removals at once each removes samples the others did not, as
-- a sample another removal took is passed over.
-- KEYS[1] the namespace's node samples, KEYS[2] its samples by when they were taken, KEYS[3] its nodes by when their
-- latest sample was taken, of which it also removes up to the count whose latest sample was taken before the time; the
-- samples of each node at the positions the arguments give.
-- ARGV[1] the call's time; ARGV[2] the time, the nodes', the samples removed were taken before; ARGV[3] the most nodes
-- to remove, at most 500; ARGV[4] the number of samples, at most 500, then for each its name and the KEYS position of
-- its node's samples.
-- Returns how many samples it removed.

local before = tonumber(ARGV[2])
local removed = 0
for i = 1, tonumber(ARGV[4]) do
  local name = ARGV[3 + 2 * i]
  local nk = tonumber(ARGV[4 + 2 * i])
  local taken = redis.call('ZSCORE', KEYS[2], name)
  if taken and tonumber(taken) < before then
    redis.call('HDEL', KEYS[1], name)
    redis.call('ZREM', KEYS[2], name)
    redis.call('ZREM', KEYS[nk], name)
    removed = removed + 1
  end
end

local gone = redis.call('ZRANGEBYSCORE', KEYS[3], '-inf', '(' .. ARGV[2], 'LIMIT', 0, ARGV[3])
for i = 1, #gone do
  redis.call('ZREM', KEYS[3], gone[i])
end

return removed
