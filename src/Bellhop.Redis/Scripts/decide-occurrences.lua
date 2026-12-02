-- Decides a recurring job's occurrences outside a write of the job (Parts/occur.lua): creates one occurrence and decides
-- it by its overlap policy, or starts the earliest waiting occurrence once nothing created before it holds it back, or,
-- when the recurring job is no longer stored, skips its waiting occurrences as Removed.
-- KEYS: at the positions the arguments give; the alert logs an occurrence's start is logged in (Parts/alert.lua) are
-- store-wide keys, the rest the namespace's.
-- ARGV[1] the call's time; ARGV[2] 'create' or 'start'; ARGV[3] and ARGV[4] the ARGV positions of the occurrence block
-- (Parts/occur.lua) and the resolution block (Parts/resolve.lua); for 'create', ARGV[5] the ARGV position of the
-- decision record; for 'start', ARGV[5] the KEYS position of the recurring job's hash, ARGV[6] the most occurrences to
-- skip, and ARGV[7] the ARGV position of the create record of the earliest waiting occurrence's job, or '0' when the
-- store read none waiting. Last, the arguments of the generation part (Parts/generation.lua), which runs first.
-- Returns {the generation read, the decisions' reply}. The decisions' reply is 'RECONCILING', having changed nothing but
-- the generation marker, while the marker is missing or flagged as reconciling; 'STALE', having changed nothing but the
-- marker, when what the store read has changed; otherwise the decisions.

local g = generation.read()
if generation.paused(g) then
  return { g, 'RECONCILING' }
end
if not occur.read(tonumber(ARGV[3]), 1) then
  return { g, 'STALE' }
end
resolve.read(tonumber(ARGV[4]))
if not resolve.verify() then
  return { g, 'STALE' }
end

local reply = {}
if ARGV[2] == 'create' then
  reply[1] = occur.decide(tonumber(ARGV[5]))
else
  local jk = tonumber(ARGV[5])
  if not redis.call('HGET', KEYS[jk], 'version') then
    reply = occur.skipWaiting('4', tonumber(ARGV[6]))
  elseif tonumber(ARGV[7]) > 0 then
    local started = occur.startFirst(tonumber(ARGV[7]))
    if started then
      reply[1] = started
    end
  else
    occur.startFirst(0)
  end
end

resolve.publish()
occur.publish()
return { g, reply }
