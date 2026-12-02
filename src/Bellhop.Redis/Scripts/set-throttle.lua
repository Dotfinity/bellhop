-- Sets, replaces or removes one throttle setting shared by every namespace: a concurrency key's Max or a rate-limit
-- key's rate limit. Removing a rate limit forgets the key's recorded starts. Publishes on the controls channel when the
-- change may admit claims it refused.
-- KEYS[1] the throttles hash, KEYS[2] the key's recorded starts.
-- ARGV[1] the call's time; ARGV[2] 'max' or 'rate'; ARGV[3] the field; ARGV[4] its new value, '' to remove it: a Max,
-- or a rate limit as the limit, the window in microseconds and its kind, separated by colons; ARGV[5] the controls
-- channel.
-- Returns 1 when the setting changed, 0 when it already was as asked.

local old = redis.call('HGET', KEYS[1], ARGV[3])
local new = ARGV[4]
if (old or '') == new then
  return 0
end

if new == '' then
  redis.call('HDEL', KEYS[1], ARGV[3])
else
  redis.call('HSET', KEYS[1], ARGV[3], new)
end

local admits
if ARGV[2] == 'max' then
  -- A key without a Max admits one job at a time.
  local before = tonumber(old or '1')
  local after = 1
  if new ~= '' then
    after = tonumber(new)
  end
  admits = after > before
elseif new == '' then
  redis.call('DEL', KEYS[2])
  admits = true
elseif old then
  local oldLimit, oldWindow, oldKind = string.match(old, '^(%d+):(%d+):(%a+)$')
  local newLimit, newWindow, newKind = string.match(new, '^(%d+):(%d+):(%a+)$')
  admits = tonumber(newLimit) > tonumber(oldLimit) or tonumber(newWindow) < tonumber(oldWindow) or newKind ~= oldKind
else
  admits = false
end
if admits then
  redis.call('PUBLISH', ARGV[5], '1')
end

return 1
