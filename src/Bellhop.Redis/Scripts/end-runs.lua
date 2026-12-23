-- Ends the processing runs of jobs: a success, with or without a result; a failed attempt, retried or dead-lettered; a
-- cancellation; a hand-back at shutdown; or the recovery of an expired lease. Each job leaves its node's working list,
-- the lease set, the counts of its queue, concurrency key and node and its key's holders (and the key the concurrency
-- keys held, once its last run ends), and enters the structures of its new state; a finished job gives up its unique
-- key, resolves its awaiting continuations and moves its batch (Parts/resolve.lua), records its occurrence's outcome
-- (Parts/outcome.lua), and, unless its batch keeps it, expires with every key of it after its state's expiry: its
-- retention plus a grace, so the retention pass removes it first. A dead-letter and a failed attempt are logged for the
-- alert rules that watch them, and, while failure rates are counted, a success or failed attempt is counted for its job
-- name (Parts/alert.lua).
-- KEYS: at the positions the arguments give; the processing controls, running counts, concurrency counters, concurrency
-- keys held, alert logs and failure-rate counts are store-wide keys, the rest the namespace's.
-- ARGV[1] the call's time; ARGV[2] the number of jobs; ARGV[3] to ARGV[5] the expiry, in whole seconds, of
-- Succeeded, Cancelled and DeadLettered jobs; ARGV[6] to ARGV[21] the KEYS positions of the lease set, the Processing
-- index, the running counts, the LongRunning counts, the cancel-requested set, the processing controls, the Enqueued,
-- Succeeded, Failed, DeadLettered and Cancelled indexes, the finished sets of Succeeded, DeadLettered and Cancelled
-- jobs, the retry set and the enqueued set; ARGV[22] the namespace's wake channel; ARGV[23] the controls channel;
-- ARGV[24] and ARGV[25] the KEYS positions of the succeeded runs and the failed attempts; ARGV[26] the ARGV position of
-- the resolution block; ARGV[27] the ARGV position a of the alert block (Parts/alert.lua), followed by a+2 and a+3 the
-- KEYS positions of the dead-letters log and its readers, a+4 the KEYS position of the failure-rate totals, and a+5 the
-- oldest minute a failure rate's window reaches back to; ARGV[27 + j] the ARGV position r of job j's record.
-- A record: r the run's end, 'succeed', 'retry', 'dead', 'cancel', 'release' or 'recover'; r+1 the id; r+2 the lease
-- token the run holds; r+3 to r+11 the KEYS positions of the job's hash, history, the node's working list for its
-- queue, its concurrency counter ('0' without a key), its unique key ('0' without one), its result, its log, its ready
-- list and its queue's priorities; r+12 the queue; r+13 the priority; r+14 the middle of the transition; r+15 the
-- time of the next attempt for 'retry'; r+16 the middle of the transition to Cancelled for an end that a requested
-- cancellation takes precedence over ('retry', 'release', or a timeout), '' for any other;
-- r+17 the queue's wake channel; r+18 the node holding the lease; r+19 '1' for a LongRunning job; r+20 the KEYS
-- position of the job's entries set; r+21 and r+22 the job's numbers among the parents and the batches of the
-- resolution block ('0' when it is no member of a stored batch); r+23 to r+25 the KEYS positions of its recurring job's
-- occurrences hash, active set and outcome hash, or '0' three times for a job of no occurrence; r+26 and r+27 the KEYS
-- positions of the failed-attempts log of the job's attempt number and its readers, or '0' twice for an end that fails
-- no attempt; r+28 the KEYS position of the job name's failure-rate counts; r+29 to r+32 the KEYS positions of the
-- namespace's sets of the jobs waiting for its concurrency key and for its rate-limit key, of the namespace's holders of
-- its concurrency key and of the store-wide concurrency keys held, '0' for a key it lacks; r+33 the number of parameters
-- that replace the job's, or '-' to keep them, then each key's field and its value; then the result: '' for none, 'json'
-- with the JSON and its size, or 'dropped' with its size. Last, the arguments of the generation part
-- (Parts/generation.lua), which runs first.
-- Returns {the generation read, the ends' reply}. The ends' reply is 'STALE', having changed nothing but the generation
-- marker and the reset record, when the continuations or batches the store read have changed; otherwise {moved,
-- resolved}: moved holds, for each job whose run it ended, {id, its state} and, for 'recover', {id, fields and values}; resolved
-- holds the jobs and the batches the ends resolved, each as {id, fields and values}.

local now = ARGV[1]
local count = tonumber(ARGV[2])
local expiry = { ['3'] = ARGV[3], ['6'] = ARGV[4], ['5'] = ARGV[5] }
local lk = tonumber(ARGV[6])
local pk = tonumber(ARGV[7])
local rc = tonumber(ARGV[8])
local lc = tonumber(ARGV[9])
local xk = tonumber(ARGV[10])
local cc = tonumber(ARGV[11])
local stateKeys = { ['1'] = tonumber(ARGV[12]), ['3'] = tonumber(ARGV[13]), ['4'] = tonumber(ARGV[14]), ['5'] = tonumber(ARGV[15]), ['6'] = tonumber(ARGV[16]) }
local finishedKeys = { ['3'] = tonumber(ARGV[17]), ['5'] = tonumber(ARGV[18]), ['6'] = tonumber(ARGV[19]) }
local yk = tonumber(ARGV[20])
local qk = tonumber(ARGV[21])
local runKeys = { succeeded = tonumber(ARGV[24]), failed = tonumber(ARGV[25]) }

local g = generation.read()
resolve.read(tonumber(ARGV[26]))
if not resolve.verify() then
  return { g, 'STALE' }
end

local a = tonumber(ARGV[27])
alert.read(a)
local deadLog = tonumber(ARGV[a + 2])
local deadReaders = tonumber(ARGV[a + 3])
local rateTotals = tonumber(ARGV[a + 4])
local counting = alert.counting()

local moved = {}
local controls = false

for j = 1, count do
  local r = tonumber(ARGV[27 + j])
  local mode = ARGV[r]
  local id = ARGV[r + 1]
  local jk = tonumber(ARGV[r + 3])
  local hk = tonumber(ARGV[r + 4])
  local fields = redis.call('HMGET', KEYS[jk], 'state', 'lease-token', 'cancel', 'lease-expires', 'attempt', 'max-attempts', 'seq', 'name',
    'concurrency')
  local held = fields[1] == '2' and fields[2] == ARGV[r + 2]
  local cancel = fields[3] == '1'
  local middle = ARGV[r + 14]
  if held then
    -- A requested cancellation takes precedence over an end that yields to it.
    if cancel and ARGV[r + 16] ~= '' then
      mode = 'cancel'
      middle = ARGV[r + 16]
    end
    if mode == 'cancel' then
      held = cancel
    elseif mode == 'recover' then
      held = tonumber(fields[4]) < tonumber(now)
    end
  end

  if held then
    local target
    if mode == 'succeed' then
      target = '3'
    elseif mode == 'retry' then
      target = '4'
    elseif mode == 'dead' then
      target = '5'
    elseif mode == 'cancel' then
      target = '6'
    elseif mode == 'release' then
      target = '1'
    elseif tonumber(fields[5]) >= tonumber(fields[6]) then
      target = '5'
    elseif cancel then
      target = '6'
    else
      target = '1'
    end

    local queue = ARGV[r + 12]
    local owner = ARGV[r + 18]
    local wk = tonumber(ARGV[r + 5])
    local counter = tonumber(ARGV[r + 6])
    local seq = fields[7]

    -- Out of processing, and out of every count the run held.
    redis.call('LREM', KEYS[wk], 1, id)
    redis.call('ZREM', KEYS[lk], id)
    redis.call('ZREM', KEYS[pk], id)
    redis.call('ZREM', KEYS[xk], id)
    if redis.call('HINCRBY', KEYS[rc], queue, -1) <= 0 then
      redis.call('HDEL', KEYS[rc], queue)
    end
    if counter > 0 then
      local holders = tonumber(ARGV[r + 31])
      redis.call('ZREM', KEYS[holders], id)
      if redis.call('DECR', KEYS[counter]) <= 0 then
        local heldKeys = tonumber(ARGV[r + 32])
        redis.call('DEL', KEYS[counter])
        redis.call('SREM', KEYS[heldKeys], fields[9])
      end
      controls = true
    end
    if redis.call('HGET', KEYS[cc], 'limit:' .. queue) then
      controls = true
    end
    if ARGV[r + 19] == '1' then
      if redis.call('HINCRBY', KEYS[lc], owner, -1) <= 0 then
        redis.call('HDEL', KEYS[lc], owner)
      end
    end
    redis.call('HDEL', KEYS[jk], 'lease-owner', 'lease-token', 'lease-expires')

    -- The run's parameters replace the job's.
    local f = r + 34
    if ARGV[r + 33] ~= '-' then
      local all = redis.call('HGETALL', KEYS[jk])
      for i = 1, #all, 2 do
        if string.sub(all[i], 1, 2) == 'p:' then
          redis.call('HDEL', KEYS[jk], all[i])
        end
      end
      for _ = 1, tonumber(ARGV[r + 33]) do
        redis.call('HSET', KEYS[jk], ARGV[f], ARGV[f + 1])
        f = f + 2
      end
    end

    local result = ARGV[f]
    if result ~= '' then
      local sk = tonumber(ARGV[r + 8])
      redis.call('DEL', KEYS[sk])
      if result == 'json' then
        redis.call('HSET', KEYS[sk], 'json', ARGV[f + 1], 'size', ARGV[f + 2])
      else
        redis.call('HSET', KEYS[sk], 'size', ARGV[f + 1], 'dropped', '1')
      end
    end

    redis.call('HSET', KEYS[jk], 'state', target, 'changed', now)
    local tk = stateKeys[target]
    redis.call('ZADD', KEYS[tk], seq, id)
    redis.call('RPUSH', KEYS[hk], '1:' .. target .. middle .. '~')

    -- A success, and an attempt that failed or was interrupted, counts in the recent counts; the entries set records
    -- the run, so the job's removal takes it out again.
    local ended
    if mode == 'succeed' then
      ended = 'succeeded'
    elseif mode ~= 'cancel' and mode ~= 'release' then
      ended = 'failed'
    end
    if ended then
      local ok = runKeys[ended]
      local ek = tonumber(ARGV[r + 20])
      redis.call('ZADD', KEYS[ok], now, ARGV[r + 2])
      redis.call('SADD', KEYS[ek], 'run:' .. string.sub(ARGV[r + 2], #id + 2) .. ':' .. ended)
    end

    -- A release at shutdown, a cancellation and a lease's expiry end no failed attempt.
    local failed = mode == 'retry' or mode == 'dead'
    if failed and tonumber(ARGV[r + 26]) > 0 then
      alert.log(tonumber(ARGV[r + 26]), tonumber(ARGV[r + 27]), id)
    end
    if target == '5' then
      alert.log(deadLog, deadReaders, id)
    end
    if counting and (failed or mode == 'succeed') then
      alert.count(rateTotals, tonumber(ARGV[r + 28]), fields[8], failed, ARGV[a + 5])
    end

    if target == '1' then
      local rk = tonumber(ARGV[r + 10])
      local qp = tonumber(ARGV[r + 11])
      if mode == 'release' then
        redis.call('HINCRBY', KEYS[jk], 'attempt', -1)
      end
      redis.call('HSET', KEYS[jk], 'enqueued', now)
      redis.call('RPUSH', KEYS[rk], id)
      redis.call('ZADD', KEYS[qp], int(-tonumber(ARGV[r + 13])), ARGV[r + 13])
      redis.call('ZADD', KEYS[qk], now, id)
      local wc = tonumber(ARGV[r + 29])
      local wr = tonumber(ARGV[r + 30])
      if wc > 0 then
        redis.call('ZADD', KEYS[wc], now, id)
      end
      if wr > 0 then
        redis.call('ZADD', KEYS[wr], now, id)
      end
      resolve.wakeOn(ARGV[22])
      resolve.wakeOn(ARGV[r + 17])
    elseif target == '4' then
      redis.call('HSET', KEYS[jk], 'retry', ARGV[r + 15])
      redis.call('ZADD', KEYS[yk], ARGV[r + 15], id)
    else
      local fk = finishedKeys[target]
      redis.call('ZADD', KEYS[fk], now, id)
      local uk = tonumber(ARGV[r + 7])
      if uk > 0 and redis.call('GET', KEYS[uk]) == id then
        redis.call('DEL', KEYS[uk])
      end
      resolve.settle(tonumber(ARGV[r + 21]), target)
      outcome.finish(jk, tonumber(ARGV[r + 23]), tonumber(ARGV[r + 24]), tonumber(ARGV[r + 25]), id, target)
      local b = tonumber(ARGV[r + 22])
      if b > 0 then
        resolve.member(b, 'u', target == '3' and '3' or 'x')
      end
      -- A member stays while its batch is open or completed: the batch's removal removes it.
      if not (b > 0 and resolve.keeps(b)) then
        local sk = tonumber(ARGV[r + 8])
        local gk = tonumber(ARGV[r + 9])
        redis.call('EXPIRE', KEYS[jk], expiry[target])
        redis.call('EXPIRE', KEYS[hk], expiry[target])
        redis.call('EXPIRE', KEYS[sk], expiry[target])
        redis.call('EXPIRE', KEYS[gk], expiry[target])
      end
    end

    if mode == 'recover' then
      moved[#moved + 1] = { id, redis.call('HGETALL', KEYS[jk]) }
    else
      moved[#moved + 1] = { id, target }
    end
  end
end

resolve.publish()
if controls then
  redis.call('PUBLISH', ARGV[23], '1')
end

return { g, { moved, resolve.reply() } }
