-- Moves jobs into Enqueued from the state they were found in: due Scheduled and Failed jobs (promotion), and Unroutable
-- jobs whose name a node now has a handler for. Each goes to the tail of its ready list, behind the jobs of its priority
-- already enqueued, and is published on its queue's wake channel.
-- KEYS: at the positions the arguments give.
-- ARGV[1] the call's time; ARGV[2] and ARGV[3] the KEYS positions of the Enqueued index and the enqueued set; ARGV[4]
-- the number of jobs; ARGV[5] the namespace's wake channel; ARGV[5 + j] the ARGV position r of job j's record.
-- A record: r the id; r+1 the state it must still be in; r+2 to r+7 the KEYS positions of its hash, history, ready list,
-- queue's priorities, the set it leaves and its state's index; r+8 '1' when it must be due by the set's score; r+9 '1'
-- to clear its retry time; r+10 its priority; r+11 its queue's wake channel; r+12 the middle of the transition; r+13
-- and r+14 the KEYS positions of the namespace's sets of the jobs waiting for its concurrency key and for its rate-limit
-- key, '0' for a key it lacks.
-- Returns the ids of the jobs it moved, in the order given.

local function int(n)
  return string.format('%.0f', n)
end

local now = ARGV[1]
local ek = tonumber(ARGV[2])
local qk = tonumber(ARGV[3])
local moved = {}
local wake = {}
local seen = {}

for j = 1, tonumber(ARGV[4]) do
  local r = tonumber(ARGV[5 + j])
  local id = ARGV[r]
  local jk = tonumber(ARGV[r + 2])
  local hk = tonumber(ARGV[r + 3])
  local rk = tonumber(ARGV[r + 4])
  local pk = tonumber(ARGV[r + 5])
  local fromSet = tonumber(ARGV[r + 6])
  local fromIndex = tonumber(ARGV[r + 7])
  local fields = redis.call('HMGET', KEYS[jk], 'state', 'seq')
  local ready = fields[1] == ARGV[r + 1]
  if ready and ARGV[r + 8] == '1' then
    local due = redis.call('ZSCORE', KEYS[fromSet], id)
    ready = due and tonumber(due) <= tonumber(now)
  end
  if ready then
    redis.call('ZREM', KEYS[fromSet], id)
    redis.call('ZREM', KEYS[fromIndex], id)
    redis.call('ZADD', KEYS[ek], fields[2], id)
    if ARGV[r + 9] == '1' then
      redis.call('HDEL', KEYS[jk], 'retry')
    end
    redis.call('HSET', KEYS[jk], 'state', '1', 'enqueued', now, 'changed', now)
    redis.call('RPUSH', KEYS[rk], id)
    redis.call('ZADD', KEYS[pk], int(-tonumber(ARGV[r + 10])), ARGV[r + 10])
    redis.call('ZADD', KEYS[qk], now, id)
    local wc = tonumber(ARGV[r + 13])
    local wr = tonumber(ARGV[r + 14])
    if wc > 0 then
      redis.call('ZADD', KEYS[wc], now, id)
    end
    if wr > 0 then
      redis.call('ZADD', KEYS[wr], now, id)
    end
    redis.call('RPUSH', KEYS[hk], '1:1' .. ARGV[r + 12] .. '~')
    moved[#moved + 1] = id
    if not seen[ARGV[r + 11]] then
      seen[ARGV[r + 11]] = true
      wake[#wake + 1] = ARGV[r + 11]
    end
  end
end

if #wake > 0 then
  redis.call('PUBLISH', ARGV[5], '1')
  for c = 1, #wake do
    redis.call('PUBLISH', wake[c], '1')
  end
end

return moved
