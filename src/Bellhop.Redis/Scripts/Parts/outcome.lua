-- Part of the scripts that move a recurring job's occurrence jobs, or skip its occurrences: keeps the set of the
-- recurring job's started occurrences whose job is unfinished, and records the recurring job's last outcome. A job an
-- occurrence started carries the field 'occurrence', the occurrence's id; the store names the keys of its recurring
-- job's occurrences hash, active set and outcome hash, and passes '0' for a job of no occurrence.
-- An occurrence's record in the occurrences hash is its state (0 Waiting, 1 Started, 2 Skipped), its scheduled time, its
-- job's id and its skip reason, separated by colons, each empty when it has none.

local outcome = {}

-- Replaces the last outcome, in the hash at KEYS position uk: its kind (0 Succeeded, 1 DeadLettered, 2 Cancelled,
-- 3 Skipped), the occurrence's id and scheduled time, its job's id ('' for none) and the skip reason ('' for none).
function outcome.record(uk, kind, occurrence, scheduled, job, skip)
  redis.call('DEL', KEYS[uk])
  redis.call('HSET', KEYS[uk], 'kind', kind, 'occurrence', occurrence, 'scheduled', scheduled, 'at', ARGV[1])
  if job ~= '' then
    redis.call('HSET', KEYS[uk], 'job', job)
  end
  if skip ~= '' then
    redis.call('HSET', KEYS[uk], 'skip', skip)
  end
end

-- The scheduled time of an occurrence's record.
function outcome.scheduled(record)
  return string.match(record, '^%d*:(%d+):')
end

-- The job id, whose hash is at KEYS position jk, has just become Succeeded ('3'), DeadLettered ('5') or Cancelled
-- ('6'): its occurrence, whose recurring job's occurrences hash, active set and outcome hash are at KEYS positions ok,
-- ak and uk, no longer holds a later one back, and its outcome becomes the recurring job's last one while the
-- occurrence is stored.
function outcome.finish(jk, ok, ak, uk, id, state)
  if ok == 0 then
    return
  end
  local occurrence = redis.call('HGET', KEYS[jk], 'occurrence')
  if not occurrence then
    return
  end
  redis.call('ZREM', KEYS[ak], occurrence)
  local record = redis.call('HGET', KEYS[ok], occurrence)
  if not record then
    return
  end
  local kind = '2'
  if state == '3' then
    kind = '0'
  elseif state == '5' then
    kind = '1'
  end
  outcome.record(uk, kind, occurrence, outcome.scheduled(record), id, '')
end

-- The job whose hash is at KEYS position jk left a finished state: its occurrence, while stored, holds a later one
-- back again.
function outcome.reopen(jk, ok, ak)
  if ok == 0 then
    return
  end
  local occurrence = redis.call('HGET', KEYS[jk], 'occurrence')
  if occurrence and redis.call('HGET', KEYS[ok], occurrence) then
    redis.call('ZADD', KEYS[ak], occurrence, occurrence)
  end
end
