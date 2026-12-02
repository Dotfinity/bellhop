-- Replaces the progress of a job while the run reporting it holds the job: the fraction, the message or none, the job's
-- current attempt and the call's time. Records no transition.
-- KEYS[1] the job's hash.
-- ARGV[1] the call's time; ARGV[2] the lease token of the run; ARGV[3] the fraction, as the round-trip text of a double;
-- ARGV[4] '1' when the report has a message, '' when it has none; ARGV[5] the message, or ''.
-- Returns 1 once the progress is stored; 'MISSING' when the job's hash does not exist, which after a reset the store may
-- answer by re-creating the run's record (recreate-run); 0, changing nothing, when the run does not hold the job.

local fields = redis.call('HMGET', KEYS[1], 'state', 'lease-token', 'attempt')
if not fields[1] then
  return 'MISSING'
end
if fields[1] ~= '2' or fields[2] ~= ARGV[2] then
  return 0
end

redis.call('HSET', KEYS[1], 'progress', ARGV[3], 'progress-attempt', fields[3] or '0', 'progress-at', ARGV[1])
if ARGV[4] == '1' then
  redis.call('HSET', KEYS[1], 'progress-message', ARGV[5])
else
  redis.call('HDEL', KEYS[1], 'progress-message')
end

return 1
