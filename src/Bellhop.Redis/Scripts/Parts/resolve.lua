-- Part of the scripts that finish or remove jobs: resolves, in the script's own step, the awaiting continuations of the
-- jobs it finishes or removes, all the way down, and the batches of the members it finishes, removes or requeues. The
-- store reads those structures first and passes its read as a block of ARGV; resolve.read takes the block's position,
-- and resolve.verify, called before the script writes anything, answers false when the structures have changed since.
-- The block: b the number n of continuations read; b+1 to b+6 the KEYS positions of the Awaiting, Enqueued and
-- Cancelled indexes, the finished set of Cancelled jobs, the enqueued set and the finished batches; b+7 the expiry of
-- Cancelled jobs in whole seconds; b+8 the namespace's wake channel; b+9 the time and the node of the transitions it
-- records, packed; b+10 the number p of parents; b+11 the number of batches; then n continuations, p parents and the
-- batches, each a record:
-- a continuation: its id; the KEYS positions of its hash, history, continuations, ready list and queue's priorities, and
-- of its unique key ('0' without one); its priority; its condition; its queue's wake channel; the KEYS positions of the
-- namespace's sets of the jobs waiting for its concurrency key and for its rate-limit key ('0' for a key it lacks); the
-- number of its awaiting continuations, then the number of each among the continuations read, by sequence.
-- a parent, a job the script may finish or remove: its id; the KEYS position of its continuations; the number of its
-- awaiting continuations, then the number of each.
-- a batch: its id; the KEYS positions of its hash, its continuations and its members; the number of its awaiting
-- continuations, then the number of each.
-- The loops run over what the block lists: a job's awaiting continuations all the way down and a batch's, as many as
-- there are, since the contract resolves them in one step.

local resolve = { nodes = {}, parents = {}, batches = {}, done = {}, jobs = {}, moved = {}, wake = {}, woken = {} }

function resolve.read(b)
  local g = resolve
  g.now = ARGV[1]
  g.awaiting = tonumber(ARGV[b + 1])
  g.enqueuedIndex = tonumber(ARGV[b + 2])
  g.cancelledIndex = tonumber(ARGV[b + 3])
  g.finishedCancelled = tonumber(ARGV[b + 4])
  g.enqueuedSet = tonumber(ARGV[b + 5])
  g.finishedBatches = tonumber(ARGV[b + 6])
  g.expiry = ARGV[b + 7]
  g.channel = ARGV[b + 8]
  g.prefix = ARGV[b + 9]
  local a = b + 12
  for i = 1, tonumber(ARGV[b]) do
    local count = tonumber(ARGV[a + 12])
    g.nodes[i] = {
      id = ARGV[a], jk = tonumber(ARGV[a + 1]), hk = tonumber(ARGV[a + 2]), ck = tonumber(ARGV[a + 3]),
      rk = tonumber(ARGV[a + 4]), pk = tonumber(ARGV[a + 5]), uk = tonumber(ARGV[a + 6]), priority = ARGV[a + 7],
      condition = ARGV[a + 8], wake = ARGV[a + 9], wc = tonumber(ARGV[a + 10]), wr = tonumber(ARGV[a + 11]),
      first = a + 13, count = count,
    }
    a = a + 13 + count
  end
  for i = 1, tonumber(ARGV[b + 10]) do
    local count = tonumber(ARGV[a + 2])
    g.parents[i] = { id = ARGV[a], ck = tonumber(ARGV[a + 1]), first = a + 3, count = count }
    a = a + 3 + count
  end
  for i = 1, tonumber(ARGV[b + 11]) do
    local count = tonumber(ARGV[a + 4])
    g.batches[i] = { id = ARGV[a], bk = tonumber(ARGV[a + 1]), ck = tonumber(ARGV[a + 2]), mk = tonumber(ARGV[a + 3]), first = a + 5, count = count }
    a = a + 5 + count
  end
end

-- Whether the set at KEYS position ck holds exactly the continuations the record lists.
local function resolveHolds(ck, first, count)
  if redis.call('ZCARD', KEYS[ck]) ~= count then
    return false
  end
  for i = 0, count - 1 do
    local node = resolve.nodes[tonumber(ARGV[first + i])]
    if not redis.call('ZSCORE', KEYS[ck], node.id) then
      return false
    end
  end
  return true
end

function resolve.verify()
  for _, node in ipairs(resolve.nodes) do
    if not resolveHolds(node.ck, node.first, node.count) then
      return false
    end
  end
  for _, parent in ipairs(resolve.parents) do
    if not resolveHolds(parent.ck, parent.first, parent.count) then
      return false
    end
  end
  for _, batch in ipairs(resolve.batches) do
    local bk = batch.bk
    if not redis.call('HGET', KEYS[bk], 'state') or not resolveHolds(batch.ck, batch.first, batch.count) then
      return false
    end
  end
  return true
end

function resolve.wakeOn(channel)
  if not resolve.woken[channel] then
    resolve.woken[channel] = true
    resolve.wake[#resolve.wake + 1] = channel
  end
end

-- Moves the awaiting continuation i to Enqueued ('1') or Cancelled ('6'), recording the reason, packed.
local function resolveMove(i, to, reason)
  local g = resolve
  local node = g.nodes[i]
  g.done[i] = true
  local jk = node.jk
  local hk = node.hk
  local ak = g.awaiting
  local seq = redis.call('HGET', KEYS[jk], 'seq')
  redis.call('ZREM', KEYS[ak], node.id)
  redis.call('HSET', KEYS[jk], 'state', to, 'changed', g.now)
  redis.call('RPUSH', KEYS[hk], '1:' .. to .. '1:7' .. g.prefix .. reason .. '~~~~')
  if to == '1' then
    local ik = g.enqueuedIndex
    local rk = node.rk
    local pk = node.pk
    local qk = g.enqueuedSet
    redis.call('ZADD', KEYS[ik], seq, node.id)
    redis.call('HSET', KEYS[jk], 'enqueued', g.now)
    redis.call('RPUSH', KEYS[rk], node.id)
    redis.call('ZADD', KEYS[pk], string.format('%.0f', -tonumber(node.priority)), node.priority)
    redis.call('ZADD', KEYS[qk], g.now, node.id)
    local wc = node.wc
    local wr = node.wr
    if wc > 0 then
      redis.call('ZADD', KEYS[wc], g.now, node.id)
    end
    if wr > 0 then
      redis.call('ZADD', KEYS[wr], g.now, node.id)
    end
    resolve.wakeOn(g.channel)
    resolve.wakeOn(node.wake)
  else
    local ik = g.cancelledIndex
    local fk = g.finishedCancelled
    local uk = node.uk
    redis.call('ZADD', KEYS[ik], seq, node.id)
    redis.call('ZADD', KEYS[fk], g.now, node.id)
    if uk > 0 and redis.call('GET', KEYS[uk]) == node.id then
      redis.call('DEL', KEYS[uk])
    end
    redis.call('EXPIRE', KEYS[jk], g.expiry)
    redis.call('EXPIRE', KEYS[hk], g.expiry)
  end
  g.jobs[#g.jobs + 1] = { node.id, redis.call('HGETALL', KEYS[jk]) }
end

-- Cancels, with reason ParentCancelled, every awaiting continuation below the cancelled ones, a level at a time, so
-- each is listed after the job it continues.
local function resolveCascade(cancelled)
  local g = resolve
  local at = 1
  while at <= #cancelled do
    local node = g.nodes[cancelled[at]]
    for c = 0, node.count - 1 do
      local i = tonumber(ARGV[node.first + c])
      if not g.done[i] then
        resolveMove(i, '6', '2:18')
        cancelled[#cancelled + 1] = i
      end
    end
    local ck = node.ck
    redis.call('DEL', KEYS[ck])
    at = at + 1
  end
end

-- Resolves the awaiting continuations of parent p, which has just become Succeeded ('3'), DeadLettered ('5') or
-- Cancelled ('6'), or is removed ('gone').
function resolve.settle(p, state)
  local g = resolve
  local parent = g.parents[p]
  local ck = parent.ck
  local cancelled = {}
  for c = 0, parent.count - 1 do
    local i = tonumber(ARGV[parent.first + c])
    if not g.done[i] then
      local condition = g.nodes[i].condition
      local to
      local reason
      if state == 'gone' then
        to, reason = '6', '2:21'
      elseif state == '6' then
        to, reason = '6', '2:18'
      elseif state == '3' then
        if condition == '1' then
          to, reason = '6', '2:17'
        else
          to, reason = '1', '2:19'
        end
      elseif state == '5' and condition ~= '0' then
        to, reason = '1', '2:20'
      end
      if to then
        redis.call('ZREM', KEYS[ck], g.nodes[i].id)
        resolveMove(i, to, reason)
        if to == '6' then
          cancelled[#cancelled + 1] = i
        end
      end
    end
  end
  resolveCascade(cancelled)
end

-- Whether batch b keeps its members from expiring: it is stored and has not succeeded.
function resolve.keeps(b)
  local bk = resolve.batches[b].bk
  local state = redis.call('HGET', KEYS[bk], 'state')
  return state ~= false and state ~= '1'
end

-- Counts a member of batch b moving from one kind of state to another: 'u' unfinished, '3' Succeeded, 'x' DeadLettered
-- or Cancelled, 'gone' removed; and, when it finished or went, moves the batch as its counts decide and releases the
-- batch continuations its new state releases. The finished batches are scored by when the batch last finished, a time
-- no stored member finished after unless it was requeued since; a member's removal scores its finished batch by its
-- creation instead, as the members left may all have finished long before.
function resolve.member(b, from, to)
  local g = resolve
  local batch = g.batches[b]
  local bk = batch.bk
  local fk = g.finishedBatches
  local state = redis.call('HGET', KEYS[bk], 'state')
  if not state then
    return
  end
  if from == 'u' then
    redis.call('HINCRBY', KEYS[bk], 'unfinished', -1)
  elseif from == '3' then
    redis.call('HINCRBY', KEYS[bk], 'succeeded', -1)
  end
  if to == 'u' then
    redis.call('HINCRBY', KEYS[bk], 'unfinished', 1)
  elseif to == '3' then
    redis.call('HINCRBY', KEYS[bk], 'succeeded', 1)
  end
  local finishedAt = g.now
  if to == 'gone' then
    finishedAt = redis.call('HGET', KEYS[bk], 'created')
    if state ~= '0' then
      redis.call('ZADD', KEYS[fk], finishedAt, batch.id)
    end
  end
  if to == 'u' or state == '1' then
    return
  end
  local counts = redis.call('HMGET', KEYS[bk], 'unfinished', 'succeeded', 'members')
  if tonumber(counts[1]) > 0 then
    return
  end
  local next
  if counts[2] == counts[3] then
    next = '1'
  elseif state == '0' then
    next = '2'
  else
    -- A completed batch whose requeued members have all finished again.
    redis.call('ZADD', KEYS[fk], finishedAt, batch.id)
    return
  end
  local ck = batch.ck
  redis.call('HSET', KEYS[bk], 'state', next)
  redis.call('ZADD', KEYS[fk], finishedAt, batch.id)
  for c = 0, batch.count - 1 do
    local i = tonumber(ARGV[batch.first + c])
    if not g.done[i] then
      local condition = g.nodes[i].condition
      local reason
      if next == '1' then
        reason = '2:22'
      elseif condition == '4' then
        reason = '2:23'
      end
      if reason then
        redis.call('ZREM', KEYS[ck], g.nodes[i].id)
        resolveMove(i, '1', reason)
      end
    end
  end
  g.moved[#g.moved + 1] = { batch.id, redis.call('HGETALL', KEYS[bk]) }
end

-- Removes batch b's hash and sets, cancelling its awaiting batch continuations with reason BatchRemoved, and those
-- below them with ParentCancelled.
function resolve.removeBatch(b)
  local g = resolve
  local batch = g.batches[b]
  local cancelled = {}
  for c = 0, batch.count - 1 do
    local i = tonumber(ARGV[batch.first + c])
    if not g.done[i] then
      resolveMove(i, '6', '2:24')
      cancelled[#cancelled + 1] = i
    end
  end
  resolveCascade(cancelled)
  local bk = batch.bk
  local ck = batch.ck
  local mk = batch.mk
  local fk = g.finishedBatches
  redis.call('DEL', KEYS[bk], KEYS[ck], KEYS[mk])
  redis.call('ZREM', KEYS[fk], batch.id)
end

function resolve.publish()
  if #resolve.wake > 0 then
    for c = 1, #resolve.wake do
      redis.call('PUBLISH', resolve.wake[c], '1')
    end
  end
end

-- The jobs the step moved, as {id, fields and values}, and the batches it moved, likewise.
function resolve.reply()
  return { resolve.jobs, resolve.moved }
end
