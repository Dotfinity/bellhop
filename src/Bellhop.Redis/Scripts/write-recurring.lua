-- Adds a recurring job, or replaces or removes one in a compare-and-set on its version, which a write that changes its
-- state, NextRunAt or definition gives it anew: only while the stored job still has the version read, the call's time
-- is before the time it must land before, and, for a trigger, the maintenance pause is off and the NextRunAt read has
-- come. A write that stops the job skips its waiting occurrences, and a trigger creates and decides its occurrences
-- (Parts/occur.lua), in the same step; a write that misses instants records them, and logs the record for the alert
-- rules that watch misses (Parts/alert.lua). Recurring job names are unique across the store: the store-wide register
-- of names says which namespace holds each. A store's first write also records its namespace in the store-wide register
-- of namespaces, which the alert rules read, once the write is decided.
-- KEYS: at the positions the arguments give; the register of names, the processing controls, the alert logs and the
-- register of namespaces are store-wide keys, the rest the namespace's.
-- ARGV[1] the call's time; ARGV[2] 'add' or 'write'; ARGV[3] the name; ARGV[4] the namespace; ARGV[5] to ARGV[10] the
-- KEYS positions of the job's hash, the NextRunAt set, the namespace's set of recurring jobs, its version counter, the
-- register of names and, for a trigger, the processing controls ('0' otherwise); ARGV[11] the version read ('' for an
-- add); ARGV[12] the time the write must land before, or ''; ARGV[13] '1' for a trigger; ARGV[14] the NextRunAt read,
-- for a trigger; ARGV[15] '1' when the call stores the job, '' for a removal; ARGV[16] its NextRunAt when it is Active
-- and has one, or ''; ARGV[17] the reason its waiting occurrences are skipped for (2 Paused, 3 Orphaned, 4 Removed), or
-- ''; ARGV[18] to ARGV[20] the ARGV positions of the occurrence block (Parts/occur.lua), the resolution block
-- (Parts/resolve.lua) and the miss record, '0' for none; ARGV[21] the KEYS position of the register of namespaces, or
-- '0' when the store recorded its namespace already; ARGV[22] the KEYS position of the namespace's recurring jobs in
-- byte order; ARGV[23] the number n of decision records (Parts/occur.lua), then the ARGV position of each, in order;
-- ARGV[24 + n] the number of the job's fields, then each field and its value.
-- The miss record, at ARGV position m: m to m+3 the KEYS positions of the miss sequence counter, the misses by id, the
-- misses by the time they were recorded and the misses' records; m+4 the recurring job's name, the instants missed and
-- dropped, packed; m+5 the number of the first decisions it records. Last, the arguments of the generation part
-- (Parts/generation.lua), which runs first: a trigger lands only while the generation marker is there and not flagged
-- as reconciling.
-- Returns {the generation read, the write's reply}. The write's reply is 'HELD' when another namespace holds the name
-- of an added job; 0 when this namespace does; none when a write lost; 'STALE', having changed nothing but the
-- generation marker and the reset record, when what the store read has changed; otherwise {the new version, or '' for a
-- removal, the decisions, {the miss's id and time} or {}}.

local now = ARGV[1]
local name = ARGV[3]
local jk = tonumber(ARGV[5])
local dk = tonumber(ARGV[6])
local nk = tonumber(ARGV[7])
local vk = tonumber(ARGV[8])
local rk = tonumber(ARGV[9])
local bk = tonumber(ARGV[22])
local decisions = tonumber(ARGV[23])

local g = generation.read()
local stored = redis.call('HGET', KEYS[jk], 'version')
if ARGV[2] == 'add' then
  local holder = redis.call('HGET', KEYS[rk], name)
  if holder and holder ~= ARGV[4] then
    return { g, 'HELD' }
  end
  if stored then
    return { g, 0 }
  end
else
  if stored ~= ARGV[11] then
    return { g }
  end
  if ARGV[12] ~= '' and tonumber(now) >= tonumber(ARGV[12]) then
    return { g }
  end
  if ARGV[13] == '1' then
    local ck = tonumber(ARGV[10])
    if redis.call('HGET', KEYS[ck], 'maintenance') == '1' or tonumber(ARGV[14]) > tonumber(now) or generation.paused(g) then
      return { g }
    end
  end
end

if not occur.read(tonumber(ARGV[18]), decisions) then
  return { g, 'STALE' }
end
resolve.read(tonumber(ARGV[19]))
if not resolve.verify() then
  return { g, 'STALE' }
end

local registry = tonumber(ARGV[21])
if registry > 0 then
  redis.call('SADD', KEYS[registry], ARGV[4])
end

redis.call('ZREM', KEYS[dk], name)
redis.call('DEL', KEYS[jk])
local version = ''
if ARGV[15] == '1' then
  version = string.format('%.0f', redis.call('INCR', KEYS[vk]))
  local f = 24 + decisions
  for _ = 1, tonumber(ARGV[f]) do
    redis.call('HSET', KEYS[jk], ARGV[f + 1], ARGV[f + 2])
    f = f + 2
  end
  redis.call('HSET', KEYS[jk], 'version', version)
  redis.call('SADD', KEYS[nk], name)
  redis.call('ZADD', KEYS[bk], 0, name)
  redis.call('HSET', KEYS[rk], name, ARGV[4])
  if ARGV[16] ~= '' then
    redis.call('ZADD', KEYS[dk], ARGV[16], name)
  end
else
  redis.call('SREM', KEYS[nk], name)
  redis.call('ZREM', KEYS[bk], name)
  if redis.call('HGET', KEYS[rk], name) == ARGV[4] then
    redis.call('HDEL', KEYS[rk], name)
  end
end

if ARGV[17] ~= '' then
  occur.skipWaiting(ARGV[17], #occur.waiting)
end

local replies = {}
for i = 1, decisions do
  replies[i] = occur.decide(tonumber(ARGV[23 + i]))
end

local miss = {}
local m = tonumber(ARGV[20])
if m > 0 then
  local sk = tonumber(ARGV[m])
  local ik = tonumber(ARGV[m + 1])
  local tk = tonumber(ARGV[m + 2])
  local ok = tonumber(ARGV[m + 3])
  local id = string.format('%.0f', redis.call('INCR', KEYS[sk]))
  local occurrences = {}
  for i = 1, tonumber(ARGV[m + 5]) do
    local d = replies[i]
    occurrences[i] = d[1] .. ':' .. d[2] .. ':' .. d[3] .. ':' .. d[4] .. ':' .. d[5]
  end
  redis.call('HSET', KEYS[ok], id, now .. ';' .. table.concat(occurrences, ',') .. ';' .. ARGV[m + 4])
  redis.call('ZADD', KEYS[ik], id, id)
  redis.call('ZADD', KEYS[tk], now, id)
  local ab = occur.alertBlock
  alert.log(tonumber(ARGV[ab + 4]), tonumber(ARGV[ab + 5]), id .. ':' .. name)
  miss = { id, now }
end

resolve.publish()
occur.publish()
return { g, { version, replies, miss } }
