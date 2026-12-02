-- Renews the lease of a processing job held under the given token: it ends at the call's time plus the duration, or
-- stays where it was when that is later. Records no transition.
-- KEYS[1] the job's hash, KEYS[2] the lease set.
-- ARGV[1] the call's time; ARGV[2] the job's id; ARGV[3] the lease token; ARGV[4] the lease duration in microseconds.
-- Returns the lease's deadline, or nil when the job is unknown, not processing or held under another token.

local fields = redis.call('HMGET', KEYS[1], 'state', 'lease-token', 'lease-expires')
if fields[1] ~= '2' or fields[2] ~= ARGV[3] then
  return nil
end

local renewed = tonumber(ARGV[1]) + tonumber(ARGV[4])
local current = tonumber(fields[3])
if current > renewed then
  renewed = current
end

renewed = string.format('%.0f', renewed)
redis.call('HSET', KEYS[1], 'lease-expires', renewed)
redis.call('ZADD', KEYS[2], renewed, ARGV[2])
return renewed
