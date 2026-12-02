-- Counts a namespace's jobs in each state and, in a window before the call's time, the runs that succeeded and the
-- attempts that failed, in one step, so the counts agree with each other. Changes nothing.
-- KEYS[1] to KEYS[9] the indexes of the nine states, KEYS[10] the succeeded runs, KEYS[11] the failed attempts.
-- ARGV[1] the call's time; ARGV[2] the window's start, exclusive: '(' and a time, or '-inf'.
-- Returns the nine counts in the order of KEYS, then the succeeded runs and the failed attempts in the window.

local function inWindow(key)
  local first = redis.call('ZRANGE', KEYS[key], ARGV[2], ARGV[1], 'BYSCORE', 'LIMIT', 0, 1)
  if #first == 0 then
    return 0
  end
  local last = redis.call('ZRANGE', KEYS[key], ARGV[1], ARGV[2], 'BYSCORE', 'REV', 'LIMIT', 0, 1)
  return redis.call('ZRANK', KEYS[key], last[1]) - redis.call('ZRANK', KEYS[key], first[1]) + 1
end

local counts = {}
for k = 1, 9 do
  counts[k] = redis.call('ZCARD', KEYS[k])
end
counts[10] = inWindow(10)
counts[11] = inWindow(11)
return counts
