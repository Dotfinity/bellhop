-- Marks Expired every Active dashboard API key whose expiry is at or before the time given, in one step: the keys the
-- set of expiring keys holds up to it, which then leave the set. A key that never expires, or was revoked, is not in it.
-- A record starts with its state and a colon, '0:' for Active.
-- KEYS[1] the namespace's API key records, KEYS[2] its Active keys that expire.
-- ARGV[1] the call's time; ARGV[2] the time to judge the expiries by, given by the calling node.
-- Returns how many keys it marked.

local due = redis.call('ZRANGEBYSCORE', KEYS[2], '-inf', ARGV[2])
local marked = 0
for i = 1, #due do
  local record = redis.call('HGET', KEYS[1], due[i])
  if record and string.sub(record, 1, 2) == '0:' then
    redis.call('HSET', KEYS[1], due[i], '2' .. string.sub(record, 2))
    marked = marked + 1
  end
end

if #due > 0 then
  redis.call('ZREMRANGEBYSCORE', KEYS[2], '-inf', ARGV[2])
end

return marked
