-- Claims a job for a node: the first of the candidates, in the order given, that is still enqueued and that the
-- processing controls and the throttles admit (ClaimJobAsync), or the one given job, answering why it was refused
-- (ClaimJobByIdAsync). The job moves from its ready list to the node's working list, into the lease set with its
-- deadline, and becomes Processing with a new lease token; a job with a concurrency key leaves the namespace's waiting
-- jobs of its keys and enters its key's holders, and the key enters the concurrency keys held.
-- KEYS: at the positions the arguments give; the controls, running counts, throttles, concurrency counters, concurrency
-- keys held and starts are store-wide keys, the rest the namespace's.
-- ARGV[1] the call's time; ARGV[2] 'next' or 'id'; ARGV[3] the claiming node; ARGV[4] the lease duration in
-- microseconds; ARGV[5] the node's LongRunning limit, or '' for none ('id' never judges it); ARGV[6] the middle of the
-- Claimed transition; ARGV[7] to ARGV[14] the KEYS positions of the processing controls, the running counts, the
-- throttles, the lease set, the Enqueued and Processing indexes, the enqueued set and the LongRunning counts;
-- ARGV[15] the number of candidates; then 17 arguments per candidate: its id, queue and priority, the KEYS positions of
-- its hash, history, ready list, queue's priorities and the node's working list for its queue, of its concurrency
-- counter and its rate-limit starts ('0' without a key), its concurrency key and rate-limit key ('' without one), '1'
-- for a LongRunning job, and the KEYS positions of the namespace's sets of the jobs waiting for its concurrency key and
-- for its rate-limit key, of the namespace's holders of its concurrency key and of the store-wide concurrency keys held
-- ('0' for a key it lacks); last, the arguments of the generation part (Parts/generation.lua).
-- Returns {the generation read, the claim's reply}. The claim's reply is {id, the job's fields and values} for the job it
-- claimed; otherwise none for 'next', and for 'id' the first refusal of 'RECONCILING', while the generation marker is
-- missing or flagged as reconciling, 'NOT_ENQUEUED', 'CONTROLS', 'KEY_HELD' and 'RATE_REACHED'.

local function int(n)
  return string.format('%.0f', n)
end

local now = tonumber(ARGV[1])
local mode = ARGV[2]
local node = ARGV[3]
local longRunningLimit = tonumber(ARGV[5])
local pc = tonumber(ARGV[7])
local rc = tonumber(ARGV[8])
local tc = tonumber(ARGV[9])
local lk = tonumber(ARGV[10])
local ek = tonumber(ARGV[11])
local sk = tonumber(ARGV[12])
local qk = tonumber(ARGV[13])
local lc = tonumber(ARGV[14])
local count = tonumber(ARGV[15])

local queues = {}
local function queueAdmits(queue)
  if queues[queue] == nil then
    local admits = redis.call('HGET', KEYS[pc], 'paused:' .. queue) ~= '1'
    local limit = redis.call('HGET', KEYS[pc], 'limit:' .. queue)
    if admits and limit then
      admits = tonumber(redis.call('HGET', KEYS[rc], queue) or '0') < tonumber(limit)
    end
    queues[queue] = admits
  end
  return queues[queue]
end

-- A key without a Max admits one job at a time.
local function keyAdmits(counter, key)
  if key == '' then
    return true
  end
  local max = tonumber(redis.call('HGET', KEYS[tc], 'max:' .. key) or '1')
  return tonumber(redis.call('GET', KEYS[counter]) or '0') < max
end

-- The rate limit as limit, window and kind, or nil when the key has none.
local function rateOf(key)
  if key == '' then
    return nil
  end
  local setting = redis.call('HGET', KEYS[tc], 'rate:' .. key)
  if not setting then
    return nil
  end
  local limit, window, kind = string.match(setting, '^(%d+):(%d+):(%a+)$')
  return { limit = tonumber(limit), window = tonumber(window), kind = kind }
end

-- A fixed window starts at a whole multiple of its length; a sliding one is its length up to now, its start excluded.
local function rateAdmits(starts, rate)
  if not rate then
    return true
  end
  local from
  if rate.kind == 'sliding' then
    from = '(' .. int(now - rate.window)
  else
    local windows = math.floor(now / rate.window)
    while windows * rate.window > now do
      windows = windows - 1
    end
    while (windows + 1) * rate.window <= now do
      windows = windows + 1
    end
    from = int(windows * rate.window)
  end
  local found = redis.call('ZRANGEBYSCORE', KEYS[starts], from, '+inf', 'LIMIT', int(rate.limit - 1), '1')
  return #found == 0
end

local function claim(c, rate)
  local id = ARGV[c]
  local queue = ARGV[c + 1]
  local jk = tonumber(ARGV[c + 3])
  local hk = tonumber(ARGV[c + 4])
  local rk = tonumber(ARGV[c + 5])
  local pk = tonumber(ARGV[c + 6])
  local wk = tonumber(ARGV[c + 7])
  local counter = tonumber(ARGV[c + 8])
  local starts = tonumber(ARGV[c + 9])
  redis.call('LREM', KEYS[rk], 1, id)
  if redis.call('LLEN', KEYS[rk]) == 0 then
    redis.call('ZREM', KEYS[pk], ARGV[c + 2])
  end
  redis.call('LPUSH', KEYS[wk], id)
  local token = id .. '-' .. redis.call('HINCRBY', KEYS[jk], 'claims', 1)
  local expires = int(now + tonumber(ARGV[4]))
  local seq = redis.call('HGET', KEYS[jk], 'seq')
  redis.call('ZADD', KEYS[lk], expires, id)
  redis.call('ZREM', KEYS[ek], id)
  redis.call('ZADD', KEYS[sk], seq, id)
  redis.call('ZREM', KEYS[qk], id)
  redis.call('HINCRBY', KEYS[jk], 'attempt', 1)
  redis.call('HSET', KEYS[jk], 'state', '2', 'lease-owner', node, 'lease-token', token, 'lease-expires', expires, 'changed', ARGV[1])
  redis.call('HINCRBY', KEYS[rc], queue, 1)
  local wc = tonumber(ARGV[c + 13])
  local wr = tonumber(ARGV[c + 14])
  if wc > 0 then
    redis.call('ZREM', KEYS[wc], id)
  end
  if wr > 0 then
    redis.call('ZREM', KEYS[wr], id)
  end
  if counter > 0 then
    local holders = tonumber(ARGV[c + 15])
    local held = tonumber(ARGV[c + 16])
    redis.call('INCR', KEYS[counter])
    redis.call('ZADD', KEYS[holders], seq, id)
    redis.call('SADD', KEYS[held], ARGV[c + 10])
  end
  if ARGV[c + 12] == '1' then
    redis.call('HINCRBY', KEYS[lc], node, 1)
  end
  -- A start is recorded only while the key has a rate limit, and only its latest Limit starts are kept.
  if rate then
    redis.call('ZADD', KEYS[starts], ARGV[1], token)
    local kept = redis.call('ZCARD', KEYS[starts])
    if kept > rate.limit then
      redis.call('ZPOPMIN', KEYS[starts], int(kept - rate.limit))
    end
  end
  redis.call('RPUSH', KEYS[hk], '1:2' .. ARGV[6] .. #token .. ':' .. token)
  return { id, redis.call('HGETALL', KEYS[jk]) }
end

local g = generation.read()
if generation.paused(g) then
  if mode == 'id' then
    return { g, 'RECONCILING' }
  end
  return { g }
end

local maintenance = redis.call('HGET', KEYS[pc], 'maintenance') == '1'

if mode == 'id' then
  local c = 16
  local jk = tonumber(ARGV[c + 3])
  if redis.call('HGET', KEYS[jk], 'state') ~= '1' then
    return { g, 'NOT_ENQUEUED' }
  end
  if maintenance or not queueAdmits(ARGV[c + 1]) then
    return { g, 'CONTROLS' }
  end
  if not keyAdmits(tonumber(ARGV[c + 8]), ARGV[c + 10]) then
    return { g, 'KEY_HELD' }
  end
  local rate = rateOf(ARGV[c + 11])
  if not rateAdmits(tonumber(ARGV[c + 9]), rate) then
    return { g, 'RATE_REACHED' }
  end
  return { g, claim(c, rate) }
end

if maintenance then
  return { g }
end

local longRunning = nil
for i = 1, count do
  local c = 16 + 17 * (i - 1)
  local jk = tonumber(ARGV[c + 3])
  if redis.call('HGET', KEYS[jk], 'state') == '1' and queueAdmits(ARGV[c + 1]) and keyAdmits(tonumber(ARGV[c + 8]), ARGV[c + 10]) then
    local admits = true
    if ARGV[c + 12] == '1' and longRunningLimit then
      if longRunning == nil then
        longRunning = tonumber(redis.call('HGET', KEYS[lc], node) or '0')
      end
      admits = longRunning < longRunningLimit
    end
    local rate = rateOf(ARGV[c + 11])
    if admits and rateAdmits(tonumber(ARGV[c + 9]), rate) then
      return { g, claim(c, rate) }
    end
  end
end

return { g }
