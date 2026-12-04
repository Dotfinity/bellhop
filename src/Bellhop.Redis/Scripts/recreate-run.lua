-- Re-creates, after a reset erased it, the record of a run this node claimed, from the claim as the store remembers it.
-- Mode 'run', for the run's lease renewal or progress write that found its job's hash missing: while the hash is
-- still missing, the marker is missing or flagged as reconciling, the store was reset since the claim and the run's
-- lease has not passed by the call's time, the job becomes Processing again under the run's token, with its lease
-- renewed, and enters every structure a Processing job is in, so queue limits, concurrency keys, unique keys and
-- recurring overlap count the run again: the lease set, the Processing index, the node's working list for its queue,
-- the queue's running count, its concurrency counter and holders, the node's LongRunning count, its occurrence's
-- record, id and active set, the namespace's queues, its index entries, and its tags among the namespace's tags. The
-- job and occurrence counters need nothing: a counter a reset erased starts again above the time of every number given
-- before it (create-jobs, Parts/occur.lua); the tag counter starts again from 1 with the tags it erased.
-- The run's unique key: a job that took it during the pause, Scheduled, Enqueued, Awaiting or Unroutable, is cancelled
-- with reason DuplicateAfterReset (Parts/cancel.lua, after Parts/resolve.lua and Parts/outcome.lua, both coming before
-- it) and the run takes the key; a holder that is finished or gone gives it up; a Processing or Failed holder, still
-- active and not one to cancel, keeps it, and the run is not re-created (REFUSED), as any run whose record is gone: two
-- active jobs never hold one key. Such a holder was claimed while the store was Ready, after an erasure outside a reset
-- (a delete by hand or an eviction) took the run's record, before the reset that let the run re-assert.
-- Not re-created: the history, which stays empty until the run ends; the run's batch, parent and continuation
-- condition, whose structures the reset erased; its progress, cancellation request and detachments; its captured log's
-- size, as the reset erased the log; its rate-limit start; and the secondary index entries other than its tags and
-- correlation id.
-- Mode 'outcome', for a run that ends, by success, failure or cancellation, and found its job's hash missing: while the
-- hash is still missing and the store was reset since the claim, writes a minimal record of the outcome, from the claim
-- as the store passes it: the job in its new state, Succeeded, DeadLettered or Cancelled, with one transition, from
-- Processing, that names the finishing node and the reason RecreatedAfterReset, and a failure's details; its state's
-- index, its finished set, its index entries, and its state's expiry on its hash and history. It holds no unique key
-- or concurrency slot, resolves no continuation or batch, and keeps no result, occurrence outcome, alert event or
-- failure-rate count.
-- KEYS: at the positions the arguments give; the running counts, the concurrency counter and the concurrency keys held
-- are store-wide keys, the rest the namespace's.
-- ARGV[1] the call's time; ARGV[2] 'run' or 'outcome'; ARGV[3] the job's id; ARGV[4] and ARGV[5] the marker and its
-- last-reset value the claim read ('' for none); ARGV[6] '1' when the node detected, joined or initialised a
-- reconciliation since the claim, '' otherwise; ARGV[7] to ARGV[9] the KEYS positions of the job's hash, history and
-- entries set; ARGV[10] the ARGV position f of the fields: f the number of fields, then each field and its value, the
-- claim's minus those the script writes or does not re-create; ARGV[11] the ARGV position e of the index entries: e the
-- number of entries, then for each the KEYS position of its index and its name in the entries set, then its tags as
-- create-jobs lays out a record's; ARGV[12] the ARGV position b of the mode's block. Last, the arguments of the
-- generation part (Parts/generation.lua), which runs first.
-- The 'run' block: b the run's lease deadline as the node remembers it; b+1 the lease duration in microseconds, '0' to
-- keep the deadline; b+2 to b+5 the KEYS positions of the lease set, the Processing index, the node's working list for
-- the job's queue and the running counts; b+6 the queue; b+7 the KEYS position of the concurrency counter, or '0'
-- without a key; b+8 the KEYS position of the LongRunning counts; b+9 the node that claimed the run; b+10 '1' for a
-- LongRunning job; b+11 the KEYS position of the namespace's queues; b+12 and b+13 the KEYS positions of its recurring
-- job's occurrences hash and active set, or '0' twice for a job of no occurrence; b+14 the KEYS position of its unique
-- key, or '0'; b+15 the key's holder the store read ('' for none); b+16 the KEYS position of that holder's hash, or
-- '0'; b+17 the ARGV position of the holder's cancel record (Parts/cancel.lua), or '0' when the store found no hash;
-- b+18 the end of the Cancelled transition, after the state the holder came from; b+19 the ARGV position of the
-- resolution block; b+20 the KEYS position of the namespace's queue names in byte order; b+21 the KEYS position of
-- its recurring job's occurrence ids, or '0' for a job of no occurrence; b+22 and b+23 the KEYS positions of the
-- namespace's holders of its concurrency key and of the store-wide concurrency keys held, or '0' twice without a key.
-- The 'outcome' block: b the new state ('3' Succeeded, '5' DeadLettered, '6' Cancelled); b+1 the middle of its
-- transition; b+2 and b+3 the KEYS positions of the state's index and its finished set; b+4 the state's expiry in
-- whole seconds.
-- Returns {the generation read, the reply}. The reply is 'PRESENT', having changed nothing but the generation marker
-- and the reset record, when the job's hash exists; 'REFUSED', likewise, when the conditions do not hold or, for 'run',
-- a Processing or Failed job holds the run's unique key; for 'run', 'STALE', likewise, when the key's holder, or the
-- continuations or batches the store read, have changed; otherwise, for 'run', {the lease's new deadline, the
-- cancellation}: {} when it cancelled no holder, or {the holder's id, the reply of cancel.job}; for 'outcome', the
-- minimal record's fields and values.

local function int(n)
  return string.format('%.0f', n)
end

local now = ARGV[1]
local id = ARGV[3]
local jk = tonumber(ARGV[7])
local ek = tonumber(ARGV[9])
local b = tonumber(ARGV[12])

-- Writes the fields given and files the job in its index entries, by its sequence number, and its tags among the
-- namespace's tags; returns that number.
local function restore()
  local f = tonumber(ARGV[10])
  for i = 1, tonumber(ARGV[f]) do
    redis.call('HSET', KEYS[jk], ARGV[f + 2 * i - 1], ARGV[f + 2 * i])
  end
  local seq = redis.call('HGET', KEYS[jk], 'seq')
  local e = tonumber(ARGV[11])
  local n = tonumber(ARGV[e])
  for i = 1, n do
    local ik = tonumber(ARGV[e + 2 * i - 1])
    redis.call('ZADD', KEYS[ik], seq, id)
    redis.call('SADD', KEYS[ek], ARGV[e + 2 * i])
  end
  local tags = e + 2 * n + 1
  local tk = tonumber(ARGV[tags + 1])
  local ck = tonumber(ARGV[tags + 2])
  for t = 1, tonumber(ARGV[tags]) do
    if not redis.call('ZSCORE', KEYS[tk], ARGV[tags + 2 + t]) then
      redis.call('ZADD', KEYS[tk], int(redis.call('INCR', KEYS[ck])), ARGV[tags + 2 + t])
    end
  end
  return seq
end

local g = generation.read()
if redis.call('HGET', KEYS[jk], 'state') then
  return { g, 'PRESENT' }
end

if ARGV[2] == 'outcome' then
  if not generation.resetSince(g, ARGV[4], ARGV[5], ARGV[6]) then
    return { g, 'REFUSED' }
  end
  local hk = tonumber(ARGV[8])
  local target = ARGV[b]
  local tk = tonumber(ARGV[b + 2])
  local fk = tonumber(ARGV[b + 3])
  local seq = restore()
  redis.call('HSET', KEYS[jk], 'state', target, 'changed', now)
  redis.call('ZADD', KEYS[tk], seq, id)
  redis.call('ZADD', KEYS[fk], now, id)
  redis.call('RPUSH', KEYS[hk], '1:' .. target .. ARGV[b + 1] .. '~')
  redis.call('EXPIRE', KEYS[jk], ARGV[b + 4])
  redis.call('EXPIRE', KEYS[hk], ARGV[b + 4])
  return { g, redis.call('HGETALL', KEYS[jk]) }
end

if not (generation.paused(g) and generation.resetSince(g, ARGV[4], ARGV[5], ARGV[6])) or tonumber(ARGV[b]) <= tonumber(now) then
  return { g, 'REFUSED' }
end

local uk = tonumber(ARGV[b + 14])
local holder = ''
local holderState = false
if uk > 0 then
  holder = redis.call('GET', KEYS[uk]) or ''
  if holder ~= ARGV[b + 15] then
    return { g, 'STALE' }
  end
  if holder ~= '' and holder ~= id then
    local hk = tonumber(ARGV[b + 16])
    holderState = redis.call('HGET', KEYS[hk], 'state')
  end
end
if holderState == '2' or holderState == '4' then
  return { g, 'REFUSED' }
end

-- A holder that never ran yields the key: it is cancelled; the store must have read it as a stored job.
local cancels = holderState == '0' or holderState == '1' or holderState == '7' or holderState == '8'
resolve.read(tonumber(ARGV[b + 19]))
if (cancels and tonumber(ARGV[b + 17]) == 0) or not resolve.verify() then
  return { g, 'STALE' }
end

local seq = restore()
local renewed = tonumber(now) + tonumber(ARGV[b + 1])
if tonumber(ARGV[b]) > renewed then
  renewed = tonumber(ARGV[b])
end
renewed = int(renewed)
local queue = ARGV[b + 6]
local owner = ARGV[b + 9]
redis.call('HSET', KEYS[jk], 'state', '2', 'lease-expires', renewed, 'changed', now)

local lk = tonumber(ARGV[b + 2])
local pk = tonumber(ARGV[b + 3])
local wk = tonumber(ARGV[b + 4])
local rc = tonumber(ARGV[b + 5])
local counter = tonumber(ARGV[b + 7])
local lc = tonumber(ARGV[b + 8])
local qs = tonumber(ARGV[b + 11])
redis.call('ZADD', KEYS[lk], renewed, id)
redis.call('ZADD', KEYS[pk], seq, id)
redis.call('LREM', KEYS[wk], 1, id)
redis.call('LPUSH', KEYS[wk], id)
redis.call('HINCRBY', KEYS[rc], queue, 1)
if counter > 0 then
  local holders = tonumber(ARGV[b + 22])
  local held = tonumber(ARGV[b + 23])
  redis.call('INCR', KEYS[counter])
  redis.call('ZADD', KEYS[holders], seq, id)
  redis.call('SADD', KEYS[held], redis.call('HGET', KEYS[jk], 'concurrency'))
end
if ARGV[b + 10] == '1' then
  redis.call('HINCRBY', KEYS[lc], owner, 1)
end
redis.call('SADD', KEYS[qs], queue)
local qn = tonumber(ARGV[b + 20])
redis.call('ZADD', KEYS[qn], 0, queue)

-- The occurrence's record keeps its scheduled time, which the job's hash does not: its job's creation stands for it.
local ok = tonumber(ARGV[b + 12])
local occurrence = redis.call('HGET', KEYS[jk], 'occurrence')
if ok > 0 and occurrence then
  local ak = tonumber(ARGV[b + 13])
  local ik = tonumber(ARGV[b + 21])
  if not redis.call('HGET', KEYS[ok], occurrence) then
    redis.call('HSET', KEYS[ok], occurrence, '1:' .. redis.call('HGET', KEYS[jk], 'created') .. ':' .. id .. ':')
  end
  redis.call('ZADD', KEYS[ik], occurrence, occurrence)
  redis.call('ZADD', KEYS[ak], occurrence, occurrence)
end

local cancelled = {}
if cancels then
  local reply = cancel.job(cancel.read(tonumber(ARGV[b + 17])), ARGV[b + 18])
  cancelled = { holder, reply }
end
if uk > 0 then
  -- SET is allowed only with NX and PX, so DEL then SET NX with a PX of a hundred years stands for a plain SET.
  redis.call('DEL', KEYS[uk])
  redis.call('SET', KEYS[uk], id, 'NX', 'PX', '3155760000000')
end

resolve.publish()
return { g, { renewed, cancelled } }
