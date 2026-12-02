-- Removes the recorded misses of recurring jobs that were recorded before a time, each once however many calls remove
-- them at once: one another call removed first is not counted.
-- KEYS[1] the misses by id, KEYS[2] the misses by the time they were recorded, KEYS[3] the misses' records.
-- ARGV[1] the call's time; ARGV[2] the time before which a record has expired; ARGV[3] the number of ids the store read,
-- at most 500; ARGV[4] on the ids.
-- Returns how many records it removed.

local removed = 0
for i = 1, tonumber(ARGV[3]) do
  local id = ARGV[3 + i]
  local at = redis.call('ZSCORE', KEYS[2], id)
  if at and tonumber(at) < tonumber(ARGV[2]) then
    redis.call('ZREM', KEYS[1], id)
    redis.call('ZREM', KEYS[2], id)
    redis.call('HDEL', KEYS[3], id)
    removed = removed + 1
  end
end
return removed
