-- Part of the scripts whose transitions are events alert rules watch (end-runs, write-recurring, decide-occurrences): logs
-- an event in the store-wide log of its kind, in the same step as the transition, and counts the ended attempts of each
-- job name for the failure rates.
-- The alert block, at ARGV position a: a the KEYS position of the notifications hash, whose 'events' counter gives each
-- event its position and whose 'rates' field is there while failure rates are counted; a+1 the namespace.
-- A log is a sorted set of events scored by position; an event is its position, the namespace and what it is about,
-- separated by colons. It is logged only while a rule version reads its log, which the version's entry in the log's
-- readers set says, and a log keeps at most its latest alert.cap events.

local alert = { cap = 100000 }

local function alertInt(n)
  return string.format('%.0f', n)
end

-- Reads the alert block at ARGV position a.
function alert.read(a)
  alert.nk = tonumber(ARGV[a])
  alert.namespace = ARGV[a + 1]
end

-- Logs an event in the log at KEYS position lk while the readers set at KEYS position rk has a reader; rest is what
-- follows the namespace in the event.
function alert.log(lk, rk, rest)
  if redis.call('ZCARD', KEYS[rk]) == 0 then
    return
  end
  local nk = alert.nk
  local position = alertInt(redis.call('HINCRBY', KEYS[nk], 'events', 1))
  redis.call('ZADD', KEYS[lk], position, position .. ':' .. alert.namespace .. ':' .. rest)
  if redis.call('ZCARD', KEYS[lk]) > alert.cap then
    redis.call('ZPOPMIN', KEYS[lk])
  end
end

-- Whether the ended attempts are counted: from the first evaluation of a failure rate on.
function alert.counting()
  local nk = alert.nk
  return redis.call('HGET', KEYS[nk], 'rates') ~= false
end

-- Counts an ended attempt of the job name, failed or not, in the totals hash at KEYS position tk and the name's counts
-- at KEYS position ck: the totals, with the minute of their latest change, and the totals at the end of each minute
-- they changed in. A count is never put before the latest minute counted. A new minute drops the counts no window
-- reaches, the latest of them kept as a window's start: at most oldest is that.
function alert.count(tk, ck, name, failed, oldest)
  local minute = math.floor(tonumber(ARGV[1]) / 60000000) * 60000000
  local attempts, failures = 0, 0
  local total = redis.call('HGET', KEYS[tk], name)
  local changed = true
  if total then
    local a, f, m = string.match(total, '^(%d+):(%d+):(%d+)$')
    attempts, failures = tonumber(a), tonumber(f)
    if tonumber(m) >= minute then
      minute = tonumber(m)
      changed = false
    end
  end
  attempts = attempts + 1
  if failed then
    failures = failures + 1
  end
  local at = alertInt(minute)
  local counts = alertInt(attempts) .. ':' .. alertInt(failures)
  redis.call('ZREMRANGEBYSCORE', KEYS[ck], at, at)
  redis.call('ZADD', KEYS[ck], at, at .. ':' .. counts)
  redis.call('HSET', KEYS[tk], name, counts .. ':' .. at)
  if changed then
    local start = redis.call('ZRANGE', KEYS[ck], oldest, '-inf', 'BYSCORE', 'REV', 'LIMIT', 0, 1, 'WITHSCORES')
    if start[2] then
      redis.call('ZREMRANGEBYSCORE', KEYS[ck], '-inf', '(' .. start[2])
    end
  end
end
