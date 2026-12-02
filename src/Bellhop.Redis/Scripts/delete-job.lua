-- Deletes a job in any state but Processing, with every key of it and its place in every structure and index.
-- KEYS[1] the job's hash, KEYS[2] its history, KEYS[3] its entries set, KEYS[4] its log, KEYS[5] its result, KEYS[6]
-- the scheduled set, KEYS[7] the retry set, KEYS[8] its ready list, KEYS[9] its queue's priorities, KEYS[10] the
-- enqueued set, KEYS[11] the Unroutable set of its name, KEYS[12] to KEYS[20] the indexes of the nine states, KEYS[21]
-- to KEYS[23] the finished sets of Succeeded, DeadLettered and Cancelled jobs, KEYS[24] the cancel-requested set,
-- KEYS[25] its unique key when ARGV[4] is '1', then the sets its entries set lists, from KEYS[26] on.
-- ARGV[1] the call's time; ARGV[2] the id; ARGV[3] its priority; ARGV[4] '1' when it has a unique key; ARGV[5] the
-- number n of its entries the store read, then each entry as its entries set records it, in the order of their sets
-- in KEYS, then for each the member it is in its set: the id for an index, the lease token for a run's outcome.
-- Returns nil when there is no such job; 'STALE' when its index entries changed since the store read them; otherwise
-- {'DELETED' or 'PROCESSING', its fields and values as the call found them, the jobs the deletion resolved as
-- {id, fields and values}}.

local id = ARGV[2]
local all = redis.call('HGETALL', KEYS[1])
if #all == 0 then
  return nil
end

local state
for i = 1, #all, 2 do
  if all[i] == 'state' then
    state = all[i + 1]
  end
end

local resolved = {}
if state == '2' then
  return { 'PROCESSING', all, resolved }
end

local entries = tonumber(ARGV[5])
if #redis.call('SMEMBERS', KEYS[3]) ~= entries then
  return 'STALE'
end
for e = 1, entries do
  if redis.call('SISMEMBER', KEYS[3], ARGV[5 + e]) == 0 then
    return 'STALE'
  end
end
for e = 1, entries do
  local ik = 25 + e
  redis.call('ZREM', KEYS[ik], ARGV[5 + entries + e])
end

if state == '1' then
  redis.call('LREM', KEYS[8], 1, id)
  if redis.call('LLEN', KEYS[8]) == 0 then
    redis.call('ZREM', KEYS[9], ARGV[3])
  end
end
for k = 6, 24 do
  if k ~= 8 and k ~= 9 then
    redis.call('ZREM', KEYS[k], id)
  end
end
if ARGV[4] == '1' and redis.call('GET', KEYS[25]) == id then
  redis.call('DEL', KEYS[25])
end
redis.call('DEL', KEYS[1], KEYS[2], KEYS[3], KEYS[4], KEYS[5])

return { 'DELETED', all, resolved }
