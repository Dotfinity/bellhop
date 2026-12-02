-- Adds a tag to a job while the run adding it holds the job: stores the tags with the new one last and files the job
-- under it in the tag index. Records no transition.
-- KEYS[1] the job's hash, KEYS[2] the tag's index set, KEYS[3] the job's entries set.
-- ARGV[1] the call's time; ARGV[2] the lease token of the run; ARGV[3] the tags the store read, packed, or '' for none;
-- ARGV[4] the tags with the new one, packed; ARGV[5] the id; ARGV[6] the tag's index set as the entries set records it.
-- Returns 1 once the tag is stored; 0, changing nothing, when the run does not hold the job; 'STALE' when its tags
-- changed since the store read them.

local fields = redis.call('HMGET', KEYS[1], 'state', 'lease-token', 'tags', 'seq')
if fields[1] ~= '2' or fields[2] ~= ARGV[2] then
  return 0
end
if (fields[3] or '') ~= ARGV[3] then
  return 'STALE'
end

redis.call('HSET', KEYS[1], 'tags', ARGV[4])
redis.call('ZADD', KEYS[2], fields[4], ARGV[5])
redis.call('SADD', KEYS[3], ARGV[6])
return 1
