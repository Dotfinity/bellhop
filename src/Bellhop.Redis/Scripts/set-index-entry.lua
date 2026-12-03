-- Adds or removes one entry of the secondary index, keeping the job's entries set in step so a removal of the job finds
-- the set, and, for an entry of the tag index, the namespace's tags: a tag enters them with its first entry and leaves
-- them with its last. The job need not exist.
-- KEYS[1] the index set of the index and value, KEYS[2] the job's entries set; for the tag index, KEYS[3] the
-- namespace's tags and KEYS[4] its tag counter.
-- ARGV[1] the call's time; ARGV[2] 'add' or 'remove'; ARGV[3] the id; ARGV[4] the score the set files it under;
-- ARGV[5] the index set as the entries set records it; ARGV[6] '1' for the tag index, '' otherwise; ARGV[7] the value.
-- Returns 1 when the entry was added or removed; 0, changing nothing, when it already was or never was there.

local tagged = ARGV[6] == '1'
if ARGV[2] == 'add' then
  if redis.call('ZSCORE', KEYS[1], ARGV[3]) then
    return 0
  end
  redis.call('ZADD', KEYS[1], ARGV[4], ARGV[3])
  redis.call('SADD', KEYS[2], ARGV[5])
  if tagged and not redis.call('ZSCORE', KEYS[3], ARGV[7]) then
    redis.call('ZADD', KEYS[3], string.format('%.0f', redis.call('INCR', KEYS[4])), ARGV[7])
  end
  return 1
end

if redis.call('ZREM', KEYS[1], ARGV[3]) == 0 then
  return 0
end
redis.call('SREM', KEYS[2], ARGV[5])
if tagged and redis.call('ZCARD', KEYS[1]) == 0 then
  redis.call('ZREM', KEYS[3], ARGV[7])
end
return 1
