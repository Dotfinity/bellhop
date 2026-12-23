-- Ends the dashboard API key with a name while it is Active: Revoked, or Expired when its expiry has come; a revoked or
-- expired key stays as it is. A record starts with its state and a colon, '0:' for Active.
-- KEYS[1] the namespace's API key records, KEYS[2] its API key names, KEYS[3] its Active keys that expire.
-- ARGV[1] the call's time; ARGV[2] the name; ARGV[3] the time to judge the expiry by, given by the calling node.
-- Returns 'revoked', 'not-active', or 'not-found' when the namespace holds no key with the name.

local hash = redis.call('HGET', KEYS[2], ARGV[2])
if not hash then
  return 'not-found'
end

local record = redis.call('HGET', KEYS[1], hash)
if not record then
  return 'not-found'
end

if string.sub(record, 1, 2) ~= '0:' then
  return 'not-active'
end

local expiry = redis.call('ZSCORE', KEYS[3], hash)
local expired = expiry and tonumber(expiry) <= tonumber(ARGV[3])
redis.call('HSET', KEYS[1], hash, (expired and '2' or '1') .. string.sub(record, 2))
redis.call('ZREM', KEYS[3], hash)
return expired and 'not-active' or 'revoked'
