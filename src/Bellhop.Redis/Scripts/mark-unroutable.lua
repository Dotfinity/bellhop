-- Marks Unroutable the enqueued jobs the store found waiting too long for a name no live node of the namespace has a
-- handler for, while the live nodes are still the ones it read and each job is still enqueued since the time it read.
-- KEYS[1] the node registry, KEYS[2] the enqueued set, KEYS[3] the Enqueued index, KEYS[4] the Unroutable index; the
-- rest at the positions the arguments give.
-- ARGV[1] the call's time; ARGV[2] the registry's lowest score of a live node, exclusive, as ZRANGEBYSCORE takes it;
-- ARGV[3] the number N of live nodes the store read, then each node's id and latest heartbeat; then the number of jobs,
-- then 11 arguments per job: its id, the KEYS positions of its hash, history, ready list, queue's priorities and the
-- Unroutable set of its name, its priority, the time it entered Enqueued as the store read it, the middle of the
-- transition, and the KEYS positions of the namespace's sets of the jobs waiting for its concurrency key and for its
-- rate-limit key, '0' for a key it lacks.
-- Returns 'STALE' when the live nodes changed since the store read them; otherwise {id, fields and values} for each
-- job it marked, in the order given.

local now = ARGV[1]
local nodes = tonumber(ARGV[3])
local live = redis.call('ZRANGEBYSCORE', KEYS[1], ARGV[2], '+inf', 'WITHSCORES', 'LIMIT', 0, string.format('%.0f', nodes + 1))
if #live ~= 2 * nodes then
  return 'STALE'
end
for n = 1, nodes do
  local a = 2 + 2 * n
  if live[2 * n - 1] ~= ARGV[a] or tonumber(live[2 * n]) ~= tonumber(ARGV[a + 1]) then
    return 'STALE'
  end
end

local marked = {}
local first = 4 + 2 * nodes
for j = 1, tonumber(ARGV[first]) do
  local c = first + 1 + 11 * (j - 1)
  local id = ARGV[c]
  local jk = tonumber(ARGV[c + 1])
  local hk = tonumber(ARGV[c + 2])
  local rk = tonumber(ARGV[c + 3])
  local pk = tonumber(ARGV[c + 4])
  local uk = tonumber(ARGV[c + 5])
  local fields = redis.call('HMGET', KEYS[jk], 'state', 'seq')
  local since = redis.call('ZSCORE', KEYS[2], id)
  if fields[1] == '1' and since and tonumber(since) == tonumber(ARGV[c + 7]) then
    redis.call('LREM', KEYS[rk], 1, id)
    if redis.call('LLEN', KEYS[rk]) == 0 then
      redis.call('ZREM', KEYS[pk], ARGV[c + 6])
    end
    redis.call('ZREM', KEYS[2], id)
    redis.call('ZREM', KEYS[3], id)
    local wc = tonumber(ARGV[c + 9])
    local wr = tonumber(ARGV[c + 10])
    if wc > 0 then
      redis.call('ZREM', KEYS[wc], id)
    end
    if wr > 0 then
      redis.call('ZREM', KEYS[wr], id)
    end
    redis.call('ZADD', KEYS[4], fields[2], id)
    redis.call('ZADD', KEYS[uk], fields[2], id)
    redis.call('HSET', KEYS[jk], 'state', '8', 'changed', now)
    redis.call('RPUSH', KEYS[hk], '1:8' .. ARGV[c + 8] .. '~')
    marked[#marked + 1] = { id, redis.call('HGETALL', KEYS[jk]) }
  end
end

return marked
