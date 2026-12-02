-- Takes, renews or releases the store-wide notification lease, held up to and including its expiry. A take gives a new
-- token, the next of the lease-token counter, zero-padded to 19 digits: a job's lease token always holds a hyphen, so no
-- token is ever given twice.
-- KEYS[1] the notifications hash.
-- ARGV[1] the call's time; ARGV[2] 'take', 'renew' or 'release'; for 'take', ARGV[3] the node and ARGV[4] the expiry;
-- for 'renew', ARGV[3] the token and ARGV[4] the expiry asked for; for 'release', ARGV[3] the token.
-- Returns, for 'take', {token, node, expiry}, or nil while an unexpired lease is held; for 'renew', the lease's expiry,
-- or nil when the token does not hold it unexpired; for 'release', 1, or 0 when the token does not hold it.

local now = tonumber(ARGV[1])
local lease = redis.call('HMGET', KEYS[1], 'token', 'node', 'expires')
local held = lease[1] and tonumber(lease[3]) >= now

if ARGV[2] == 'take' then
  if held then
    return nil
  end
  local token = string.format('%019d', redis.call('HINCRBY', KEYS[1], 'tokens', 1))
  redis.call('HSET', KEYS[1], 'token', token, 'node', ARGV[3], 'expires', ARGV[4])
  return { token, ARGV[3], ARGV[4] }
end

if ARGV[2] == 'renew' then
  if not held or lease[1] ~= ARGV[3] then
    return nil
  end
  local expires = lease[3]
  if tonumber(ARGV[4]) > tonumber(expires) then
    expires = ARGV[4]
    redis.call('HSET', KEYS[1], 'expires', expires)
  end
  return expires
end

if lease[1] ~= ARGV[3] then
  return 0
end
redis.call('HDEL', KEYS[1], 'token', 'node', 'expires')
return 1
