-- Creates the jobs of one create call, one job or a bulk call's, each under the namespace's next sequence number, but a
-- job whose unique key an active job holds.
-- KEYS[1] the sequence counter; every other key at the position the arguments give.
-- ARGV[1] the call's time; ARGV[2] the sequence number the store read (0 when none); ARGV[3] the number of id slots;
-- ARGV[4] the KEYS position of the first slot: slot k is the job of sequence number ARGV[2] + k, and its job hash,
-- history and entries set are at ARGV[4] + 3 * (k - 1) and the two positions after it; ARGV[5] the number of jobs;
-- ARGV[6] what follows the zero-padded sequence number in an id; ARGV[7] the namespace's wake channel; ARGV[7 + j] the
-- ARGV position r of job j's record.
-- A record: r the state to create the job in ('0' Scheduled, '1' Enqueued); r+1 the priority; r+2 the KEYS position of
-- the state's index; r+3 that of the ready list, or of the scheduled set for a scheduled job; r+4 and r+5 those of the
-- queue's priorities and of the enqueued set, '0' for a scheduled job; r+6 the scheduled time, or ''; r+7 the KEYS
-- position of the unique key, or '0'; r+8 the holder the store read, or ''; r+9 the KEYS position of that holder's hash,
-- or '0'; r+10 the duplicate policy: 'i' leaves the holder, 'e' fails the whole call, 'r' moves a scheduled holder's
-- time; r+11 the middle of the Created transition; r+12 the queue's wake channel; r+13 to r+18 the name, queue, payload,
-- max attempts, retry delays and timeout; r+19 the number of further fields, then each field and its value; then the
-- number of index entries, then for each the KEYS position of its set and the member the entries set records; then the
-- KEYS position of the namespace's queues.
-- Returns 'STALE' when what the store read has changed, so it reads again; {'ERROR', j, holder} when the policy of job j
-- is 'e' and an active job holds its key, having written nothing; otherwise, per job in order, 'c:' and the new job's id,
-- 'd:' and the id of the active job holding its key, or 'r:' and the id of the scheduled holder whose time it moved.

local function int(n)
  return string.format('%.0f', n)
end

-- Scheduled, Enqueued, Processing, Failed, Awaiting and Unroutable jobs hold their unique keys.
local active = { ['0'] = true, ['1'] = true, ['2'] = true, ['4'] = true, ['7'] = true, ['8'] = true }

local now = ARGV[1]
local base = tonumber(ARGV[2])
local first = tonumber(ARGV[4])
local count = tonumber(ARGV[5])
local current = tonumber(redis.call('GET', KEYS[1]) or '0')

-- Every key is decided before anything is written, so a call that fails writes nothing.
local decided = {}
local creating = 0
for j = 1, count do
  local r = tonumber(ARGV[7 + j])
  local unique = tonumber(ARGV[r + 7])
  local held = false
  if unique > 0 then
    local holder = redis.call('GET', KEYS[unique])
    if holder and holder ~= ARGV[r + 8] then
      return 'STALE'
    end
    if holder then
      local hk = tonumber(ARGV[r + 9])
      local state = redis.call('HGET', KEYS[hk], 'state')
      if state and active[state] then
        if ARGV[r + 10] == 'e' then
          return { 'ERROR', j, holder }
        elseif ARGV[r + 10] == 'r' and ARGV[r] == '0' and state == '0' then
          held = 'r:' .. holder
        else
          held = 'd:' .. holder
        end
      end
    end
  end
  decided[j] = held
  if not held then
    creating = creating + 1
  end
end

-- The ids the store named keys for run out when other creates took sequence numbers meanwhile.
if current < base or current + creating > base + tonumber(ARGV[3]) then
  return 'STALE'
end

local results = {}
local channels = {}
local seen = {}
for j = 1, count do
  local r = tonumber(ARGV[7 + j])
  if decided[j] then
    if string.sub(decided[j], 1, 2) == 'r:' then
      local hk = tonumber(ARGV[r + 9])
      local due = tonumber(ARGV[r + 3])
      redis.call('HSET', KEYS[hk], 'scheduled', ARGV[r + 6])
      redis.call('ZADD', KEYS[due], ARGV[r + 6], string.sub(decided[j], 3))
    end
    results[j] = decided[j]
  else
    local seq = redis.call('INCR', KEYS[1])
    local id = string.format('%019d', seq) .. ARGV[6]
    local score = int(seq)
    local jk = first + 3 * (seq - base - 1)
    local hk = jk + 1
    local ek = jk + 2
    local state = ARGV[r]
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
    local queues = tonumber(ARGV[f])
    redis.call('SADD', KEYS[queues], ARGV[r + 14])
    local sk = tonumber(ARGV[r + 2])
    local place = tonumber(ARGV[r + 3])
    redis.call('ZADD', KEYS[sk], score, id)
    if ARGV[r + 6] ~= '' then
      redis.call('HSET', KEYS[jk], 'scheduled', ARGV[r + 6])
    end
    if state == '1' then
      local pk = tonumber(ARGV[r + 4])
      local qk = tonumber(ARGV[r + 5])
      redis.call('HSET', KEYS[jk], 'enqueued', now)
      redis.call('RPUSH', KEYS[place], id)
      redis.call('ZADD', KEYS[pk], int(-tonumber(ARGV[r + 1])), ARGV[r + 1])
      redis.call('ZADD', KEYS[qk], now, id)
      if not seen[ARGV[r + 12]] then
        seen[ARGV[r + 12]] = true
        channels[#channels + 1] = ARGV[r + 12]
      end
    else
      redis.call('ZADD', KEYS[place], ARGV[r + 6], id)
    end
    local unique = tonumber(ARGV[r + 7])
    if unique > 0 then
      -- A key a finished or deleted job left behind is free; the key lives as long as its job holds it.
      redis.call('DEL', KEYS[unique])
      redis.call('SET', KEYS[unique], id, 'NX', 'PX', '3155760000000')
    end
    redis.call('RPUSH', KEYS[hk], '1:' .. state .. ARGV[r + 11] .. '~')
    results[j] = 'c:' .. id
  end
end

if #channels > 0 then
  redis.call('PUBLISH', ARGV[7], '1')
  for c = 1, #channels do
    redis.call('PUBLISH', channels[c], '1')
  end
end

return results
