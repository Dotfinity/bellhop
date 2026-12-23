-- Holds or releases the store-wide notification lease, held up to and including its expiry. A hold takes it when it is
-- free, or extends the one its node has. A take gives a new token, the next of the lease-token counter, zero-padded to 19 digits: a job's lease token always holds a hyphen, so no
-- token is ever given twice.
-- KEYS[1] the notifications hash.
-- ARGV[1] the call's time; ARGV[2] 'hold' or 'release'; for 'hold', ARGV[3] the node and ARGV[4] the expiry asked for;
-- for 'release', ARGV[3] the token.
-- Returns, for 'hold', {token, node, expiry}, or nil while another node holds an unexpired lease; for 'release', 1, or 0
-- when the token does not hold it.

local now = tonumber(ARGV[1])
local lease = redis.call('HMGET', KEYS[1], 'token', 'node', 'expires')

if ARGV[2] == 'hold' then
  local token, expires = lease[1], ARGV[4]
  if token and tonumber(lease[3]) >= now then
    if lease[2] ~= ARGV[3] then
      return nil
    end
    if tonumber(lease[3]) > tonumber(expires) then
      expires = lease[3]
    end
  else
    token = string.format('%019d', redis.call('HINCRBY', KEYS[1], 'tokens', 1))
  end
  redis.call('HSET', KEYS[1], 'token', token, 'node', ARGV[3], 'expires', expires)
  return { token, ARGV[3], expires }
end

if lease[1] ~= ARGV[3] then
  return 0
end
redis.call('HDEL', KEYS[1], 'token', 'node', 'expires')
return 1
