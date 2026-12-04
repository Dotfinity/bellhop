-- Part of the scripts that create jobs: writes a new job from its record, laid out as create-jobs documents a record
-- (r is the record's ARGV position): its hash with its further fields, its index entries with the entries set that
-- lists them, its tags among the namespace's tags, and its queue among the namespace's queues, in their set and in the
-- set of their names in byte order; and puts an enqueued job at the tail of its ready list, and in the sets of the
-- jobs waiting for its concurrency key and its rate-limit key. The caller adds the job to its state's index and records
-- its transition.

local create = {}

-- The ARGV position, in record r, of the KEYS position of the namespace's queues: after the record's further fields,
-- its index entries and its tags. The KEYS positions of the queue names in byte order, of the jobs waiting for the
-- job's concurrency key and of those waiting for its rate-limit key follow it.
local function createQueuesAt(r)
  local e = r + 20 + 2 * tonumber(ARGV[r + 19])
  local g = e + 1 + 2 * tonumber(ARGV[e])
  return g + 3 + tonumber(ARGV[g])
end

-- Writes job id, of sequence number score (a decimal string), in state, into the hash at KEYS position jk and the
-- entries set at KEYS position ek.
function create.store(r, jk, ek, id, score, state)
  local now = ARGV[1]
  redis.call('HSET', KEYS[jk], 'seq', score, 'state', state, 'name', ARGV[r + 13], 'queue', ARGV[r + 14],
    'priority', ARGV[r + 1], 'payload', ARGV[r + 15], 'created', now, 'changed', now, 'attempt', '0',
    'max-attempts', ARGV[r + 16], 'retry-delays', ARGV[r + 17], 'timeout', ARGV[r + 18])
  local f = r + 20
  for _ = 1, tonumber(ARGV[r + 19]) do
    redis.call('HSET', KEYS[jk], ARGV[f], ARGV[f + 1])
    f = f + 2
  end
  local entries = tonumber(ARGV[f])
  f = f + 1
  for _ = 1, entries do
    local ik = tonumber(ARGV[f])
    redis.call('ZADD', KEYS[ik], score, id)
    redis.call('SADD', KEYS[ek], ARGV[f + 1])
    f = f + 2
  end
  -- A tag enters the namespace's tags under the counter's next number, so the tags page in the order they entered.
  local tk = tonumber(ARGV[f + 1])
  local ck = tonumber(ARGV[f + 2])
  for t = 1, tonumber(ARGV[f]) do
    local tag = ARGV[f + 2 + t]
    if not redis.call('ZSCORE', KEYS[tk], tag) then
      redis.call('ZADD', KEYS[tk], string.format('%.0f', redis.call('INCR', KEYS[ck])), tag)
    end
  end
  f = f + 3 + tonumber(ARGV[f])
  local queues = tonumber(ARGV[f])
  redis.call('SADD', KEYS[queues], ARGV[r + 14])
  local queueNames = tonumber(ARGV[f + 1])
  redis.call('ZADD', KEYS[queueNames], 0, ARGV[r + 14])
end

-- Puts the enqueued job id, whose hash is at KEYS position jk, at the tail of its ready list, among its queue's
-- priorities, in the enqueued set, and in the sets of the jobs waiting for its keys.
function create.enqueue(r, jk, id)
  local now = ARGV[1]
  local place = tonumber(ARGV[r + 3])
  local pk = tonumber(ARGV[r + 4])
  local qk = tonumber(ARGV[r + 5])
  redis.call('HSET', KEYS[jk], 'enqueued', now)
  redis.call('RPUSH', KEYS[place], id)
  redis.call('ZADD', KEYS[pk], string.format('%.0f', -tonumber(ARGV[r + 1])), ARGV[r + 1])
  redis.call('ZADD', KEYS[qk], now, id)
  local w = createQueuesAt(r)
  local wc = tonumber(ARGV[w + 2])
  local wr = tonumber(ARGV[w + 3])
  if wc > 0 then
    redis.call('ZADD', KEYS[wc], now, id)
  end
  if wr > 0 then
    redis.call('ZADD', KEYS[wr], now, id)
  end
end

-- The KEYS positions of the sets of the jobs waiting for the keys of the job of record r, '0' for a key it lacks.
function create.waiting(r)
  local w = createQueuesAt(r)
  return tonumber(ARGV[w + 2]), tonumber(ARGV[w + 3])
end
