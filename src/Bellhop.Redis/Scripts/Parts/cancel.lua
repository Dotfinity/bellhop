-- Part of the scripts that cancel jobs, for an application or an operator, or for a recurring job's occurrence: a
-- Scheduled, Enqueued, Failed, Awaiting or Unroutable job becomes Cancelled at once, leaves every structure of its
-- state, resolves its awaiting continuations and moves its batch (Parts/resolve.lua), and records its occurrence's
-- outcome (Parts/outcome.lua), both parts coming before it; a Processing job keeps running with its cancellation
-- recorded as requested; a finished job is left as it is.
-- A cancel record, at ARGV position c: c the job's id; c+1 to c+18 the KEYS positions of its hash, its history, the
-- scheduled set, the retry set, its ready list, its queue's priorities, the enqueued set, the Unroutable set of its
-- name, the Scheduled, Enqueued, Failed, Awaiting and Unroutable indexes, the Cancelled index, the finished set of
-- Cancelled jobs, the cancel-requested set, its result and its log; c+19 the expiry of Cancelled jobs in whole
-- seconds; c+20 its priority; c+21 the KEYS position of its unique key, or '0'; c+22 and c+23 its numbers among the
-- resolution block's parents and batches ('0' for none); c+24 the KEYS position of the set of awaiting continuations
-- that lists it, its parent's or its batch's, or '0' when it continues nothing; c+25 to c+27 the KEYS positions of its
-- recurring job's occurrences hash, active set and outcome hash, or '0' three times for a job of no occurrence; c+28 and
-- c+29 the KEYS positions of the namespace's sets of the jobs waiting for its concurrency key and for its rate-limit key,
-- '0' for a key it lacks.

local cancel = {}

-- The cancel record at ARGV position c, as cancel.job takes it.
function cancel.read(c)
  return {
    id = ARGV[c], jk = tonumber(ARGV[c + 1]), hk = tonumber(ARGV[c + 2]), scheduled = tonumber(ARGV[c + 3]),
    retry = tonumber(ARGV[c + 4]), ready = tonumber(ARGV[c + 5]), priorities = tonumber(ARGV[c + 6]),
    enqueued = tonumber(ARGV[c + 7]), unroutable = tonumber(ARGV[c + 8]), scheduledIndex = tonumber(ARGV[c + 9]),
    enqueuedIndex = tonumber(ARGV[c + 10]), failedIndex = tonumber(ARGV[c + 11]), awaitingIndex = tonumber(ARGV[c + 12]),
    unroutableIndex = tonumber(ARGV[c + 13]), cancelledIndex = tonumber(ARGV[c + 14]), finished = tonumber(ARGV[c + 15]),
    requested = tonumber(ARGV[c + 16]), result = tonumber(ARGV[c + 17]), log = tonumber(ARGV[c + 18]),
    expiry = ARGV[c + 19], priority = ARGV[c + 20], uk = tonumber(ARGV[c + 21]), parent = tonumber(ARGV[c + 22]),
    batch = tonumber(ARGV[c + 23]), awaited = tonumber(ARGV[c + 24]), occurrences = tonumber(ARGV[c + 25]),
    active = tonumber(ARGV[c + 26]), outcome = tonumber(ARGV[c + 27]), waitingConcurrency = tonumber(ARGV[c + 28]),
    waitingRate = tonumber(ARGV[c + 29]),
  }
end

-- The entries a list gained after its first n.
local function cancelSince(list, n)
  local since = {}
  for i = n + 1, #list do
    since[#since + 1] = list[i]
  end
  return since
end

-- Cancels job j, a cancel record as cancel.read gives it; after is the end of the Cancelled transition after the state
-- the job came from. Returns nil when there is no such job; otherwise {the state it was in, 1 when the call changed it
-- or 0, its fields and values as the call left it, {the jobs, the batches} its cancellation resolved}.
function cancel.job(j, after)
  local now = ARGV[1]
  local id = j.id
  local jk = j.jk
  local fields = redis.call('HMGET', KEYS[jk], 'state', 'seq', 'cancel')
  local state = fields[1]
  if not state then
    return nil
  end

  local jobs = #resolve.jobs
  local batches = #resolve.moved
  if state == '2' then
    if fields[3] == '1' then
      return { state, 0, redis.call('HGETALL', KEYS[jk]), { {}, {} } }
    end
    local xk = j.requested
    redis.call('HSET', KEYS[jk], 'cancel', '1')
    redis.call('ZADD', KEYS[xk], fields[2], id)
    return { state, 1, redis.call('HGETALL', KEYS[jk]), { {}, {} } }
  end

  if state == '0' then
    local sk = j.scheduled
    local ik = j.scheduledIndex
    redis.call('ZREM', KEYS[sk], id)
    redis.call('ZREM', KEYS[ik], id)
  elseif state == '1' then
    local rk = j.ready
    local pk = j.priorities
    local qk = j.enqueued
    local ik = j.enqueuedIndex
    local wc = j.waitingConcurrency
    local wr = j.waitingRate
    redis.call('LREM', KEYS[rk], 1, id)
    if redis.call('LLEN', KEYS[rk]) == 0 then
      redis.call('ZREM', KEYS[pk], j.priority)
    end
    redis.call('ZREM', KEYS[qk], id)
    redis.call('ZREM', KEYS[ik], id)
    if wc > 0 then
      redis.call('ZREM', KEYS[wc], id)
    end
    if wr > 0 then
      redis.call('ZREM', KEYS[wr], id)
    end
  elseif state == '4' then
    local yk = j.retry
    local ik = j.failedIndex
    redis.call('ZREM', KEYS[yk], id)
    redis.call('ZREM', KEYS[ik], id)
    redis.call('HDEL', KEYS[jk], 'retry')
  elseif state == '7' then
    local ik = j.awaitingIndex
    local ak = j.awaited
    redis.call('ZREM', KEYS[ik], id)
    if ak > 0 then
      redis.call('ZREM', KEYS[ak], id)
    end
  elseif state == '8' then
    local uk = j.unroutable
    local ik = j.unroutableIndex
    redis.call('ZREM', KEYS[uk], id)
    redis.call('ZREM', KEYS[ik], id)
  else
    return { state, 0, redis.call('HGETALL', KEYS[jk]), { {}, {} } }
  end

  local hk = j.hk
  local ck = j.cancelledIndex
  local fk = j.finished
  redis.call('HSET', KEYS[jk], 'state', '6', 'changed', now)
  redis.call('ZADD', KEYS[ck], fields[2], id)
  redis.call('ZADD', KEYS[fk], now, id)
  redis.call('RPUSH', KEYS[hk], '1:6' .. '1:' .. state .. after .. '~')
  local uk = j.uk
  if uk > 0 and redis.call('GET', KEYS[uk]) == id then
    redis.call('DEL', KEYS[uk])
  end
  if j.parent > 0 then
    resolve.settle(j.parent, '6')
  end
  outcome.finish(jk, j.occurrences, j.active, j.outcome, id, '6')
  local b = j.batch
  if b > 0 then
    resolve.member(b, 'u', 'x')
  end
  -- A member stays while its batch is open or completed: the batch's removal removes it.
  if not (b > 0 and resolve.keeps(b)) then
    redis.call('EXPIRE', KEYS[jk], j.expiry)
    redis.call('EXPIRE', KEYS[hk], j.expiry)
    local sk = j.result
    local gk = j.log
    if sk > 0 then
      redis.call('EXPIRE', KEYS[sk], j.expiry)
    end
    if gk > 0 then
      redis.call('EXPIRE', KEYS[gk], j.expiry)
    end
  end

  return { state, 1, redis.call('HGETALL', KEYS[jk]), { cancelSince(resolve.jobs, jobs), cancelSince(resolve.moved, batches) } }
end
