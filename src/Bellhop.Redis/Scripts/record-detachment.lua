-- Records, once, that the handler of an attempt kept running after its node gave it up: in the job's hash, under the
-- lease token of the claim that started the attempt. Records no transition.
-- KEYS[1] the job's hash.
-- ARGV[1] the call's time; ARGV[2] the lease token; ARGV[3] the claim's number in the token; ARGV[4] the detachment.
-- Returns 1 when the attempt is recorded, by this call or an earlier one; 0 when the job has no attempt of that claim.

local claims = redis.call('HGET', KEYS[1], 'claims')
if not claims or tonumber(ARGV[3]) > tonumber(claims) then
  return 0
end

if not redis.call('HGET', KEYS[1], 'detached:' .. ARGV[2]) then
  redis.call('HSET', KEYS[1], 'detached:' .. ARGV[2], ARGV[4])
end

return 1
