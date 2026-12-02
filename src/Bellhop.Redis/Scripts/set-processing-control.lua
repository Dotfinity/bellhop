-- Sets or removes one processing control shared by every namespace: the maintenance pause, a queue's pause or a queue's
-- concurrency limit; publishes on the controls channel when the change may admit claims it refused.
-- KEYS[1] the processing controls hash.
-- ARGV[1] the call's time; ARGV[2] the field; ARGV[3] its new value, '' to remove it; ARGV[4] 'limit' for a limit,
-- whose rise or removal admits claims, or 'pause' for a pause, whose removal does; ARGV[5] the controls channel.
-- Returns 1 when the control changed, 0 when it already was as asked.

local old = redis.call('HGET', KEYS[1], ARGV[2])
local new = ARGV[3]
if (old or '') == new then
  return 0
end

if new == '' then
  redis.call('HDEL', KEYS[1], ARGV[2])
else
  redis.call('HSET', KEYS[1], ARGV[2], new)
end

local admits
if ARGV[4] == 'limit' then
  admits = new == '' or (old and tonumber(new) > tonumber(old))
else
  admits = new == ''
end
if admits then
  redis.call('PUBLISH', ARGV[5], '1')
end

return 1
