-- Part of the scripts that create jobs: writes a new job from its record, laid out as create-jobs documents a record
-- (r is the record's ARGV position): its hash with its further fields, its index entries with the entries set that
-- lists them, its tags among the namespace's tags, and its queue among the namespace's queues, in their set and in the
-- set of their names in byte order; and puts an enqueued job at the tail of its ready list. The caller adds the job to
-- its state's index and records its transition.

local create = {}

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
-- priorities and in the enqueued set.
function create.enqueue(r, jk, id)
  local now = ARGV[1]
  local place = tonumber(ARGV[r + 3])
  local pk = tonumber(ARGV[r + 4])
  local qk = tonumber(ARGV[r + 5])
  redis.call('HSET', KEYS[jk], 'enqueued', now)
  redis.call('RPUSH', KEYS[place], id)
  redis.call('ZADD', KEYS[pk], string.format('%.0f', -tonumber(ARGV[r + 1])), ARGV[r + 1])
  redis.call('ZADD', KEYS[qk], now, id)
end
