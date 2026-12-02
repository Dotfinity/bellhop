-- Evaluates an alert rule for the holder of the notification lease (Parts/notify.lua), in one step with the lease check:
-- starts a rule version the store has no record of, or fires the rule for the events and lost nodes the store read
-- after the version's point and moves the point on, marking each event delivered for the rule's name; and fires it for
-- the subjects its condition holds for that nothing holds back. Each firing is decided as a rule's firing is.
-- KEYS[1] to KEYS[14] as Parts/notify.lua lays them out; KEYS[15] the rule versions; the rest at the positions the
-- arguments give. Every key is store-wide.
-- ARGV[1] the call's time; ARGV[2] the token; ARGV[3] 'events' for a rule that watches events, 'conditions' for one
-- that watches a condition only; ARGV[4] the version's field; ARGV[5] its record as the store read it, '' when it read
-- none; ARGV[6] the rule's name; ARGV[7] the end of the cooldowns a firing opens; ARGV[8] the cap; ARGV[9] MaxFirings;
-- ARGV[10] the latest heartbeat of a node lost by now, where a version that starts begins reading lost nodes; ARGV[11]
-- '1' when failure rates are counted from now on.
-- ARGV[12] the number of logs the version reads, then each: 'e' or 's' (the position of the version it moves: its events
-- or its occurrence starts), the KEYS positions of the log, its readers and its marks, the position reached, the number
-- of events read, then each event's position, '1' when it fires, and its subject.
-- Then '1' with the lost nodes, '0' without: the KEYS position of the nodes' marks, the oldest heartbeat a mark is kept
-- for, the heartbeat and node the version has read up to ('' for every node at it), the number of lost nodes read,
-- then each node's mark, heartbeat and subject.
-- Then the number of the condition's subjects, then each, in order.
-- A version's record is its id, its position among its events, its position among occurrence starts, and the heartbeat
-- and node it has read lost nodes up to, separated by colons, the node last.
-- Returns nil, having changed nothing, when the token does not hold the lease; 'STALE', having changed nothing, when
-- the version's record is not the one the store read; otherwise {1 when it started the version, the deliveries, 1 when
-- MaxFirings events, nodes or subjects were fired or read}.

local node = notify.holder(ARGV[2])
if not node then
  return nil
end

local now = ARGV[1]
local rule = ARGV[6]
local ends = ARGV[7]
local cap = tonumber(ARGV[8])
local max = tonumber(ARGV[9])
local deliveries = {}
local more = 0

-- Notes that failure rates are counted from now on; called once the call is known not to answer STALE.
local function countRates()
  if ARGV[11] == '1' and not redis.call('HGET', KEYS[1], 'rates') then
    redis.call('HSET', KEYS[1], 'rates', now)
  end
end

-- Fires the rule for the subject of an event whose mark, at KEYS position mk with the score given, the rule's name has
-- not yet; marks it.
local function fireOnce(mk, mark, score, subject)
  local member = rule .. notify.sep .. mark
  if redis.call('ZSCORE', KEYS[mk], member) then
    return
  end
  local id = notify.fire(rule, subject, ends, cap, node)
  redis.call('ZADD', KEYS[mk], score, member)
  deliveries[#deliveries + 1] = notify.reply(id)
end

local p = 12
if ARGV[3] == 'events' then
  local stored = redis.call('HGET', KEYS[15], ARGV[4])
  local logs = tonumber(ARGV[p])
  if ARGV[5] == '' then
    countRates()
    if stored then
      return { 0, {}, 0 }
    end
    local version = string.format('%.0f', redis.call('HINCRBY', KEYS[1], 'versions', 1))
    local present = redis.call('HGET', KEYS[1], 'events') or '0'
    redis.call('HSET', KEYS[15], ARGV[4], version .. ':' .. present .. ':' .. present .. ':' .. ARGV[10] .. ':')
    p = p + 1
    for _ = 1, logs do
      local rk = tonumber(ARGV[p + 2])
      redis.call('ZADD', KEYS[rk], present, version)
      p = p + 6 + 3 * tonumber(ARGV[p + 5])
    end
    return { 1, {}, 0 }
  end
  if stored ~= ARGV[5] then
    return 'STALE'
  end
  countRates()

  local version, events, starts, nodesAt, nodesNode = string.match(stored, '^(%d+):(%d+):(%d+):(%-?%d+):(.*)$')
  p = p + 1
  for _ = 1, logs do
    local slot = ARGV[p]
    local lk = tonumber(ARGV[p + 1])
    local rk = tonumber(ARGV[p + 2])
    local mk = tonumber(ARGV[p + 3])
    local reached = ARGV[p + 4]
    local count = tonumber(ARGV[p + 5])
    p = p + 6
    for _ = 1, count do
      if ARGV[p + 1] == '1' then
        fireOnce(mk, ARGV[p], ARGV[p], ARGV[p + 2])
      end
      p = p + 3
    end
    if count == max then
      more = 1
    end
    if slot == 'e' then
      events = reached
    else
      starts = reached
    end

    -- What every version reading the log has read past goes, and so do the marks of events no longer logged.
    redis.call('ZADD', KEYS[rk], reached, version)
    local slowest = redis.call('ZRANGE', KEYS[rk], '-inf', '+inf', 'BYSCORE', 'LIMIT', 0, 1, 'WITHSCORES')
    redis.call('ZREMRANGEBYSCORE', KEYS[lk], '-inf', slowest[2])
    local oldest = redis.call('ZRANGE', KEYS[lk], '-inf', '+inf', 'BYSCORE', 'LIMIT', 0, 1, 'WITHSCORES')
    if oldest[2] then
      redis.call('ZREMRANGEBYSCORE', KEYS[mk], '-inf', '(' .. oldest[2])
    else
      redis.call('DEL', KEYS[mk])
    end
  end

  if ARGV[p] == '1' then
    local mk = tonumber(ARGV[p + 1])
    local kept = ARGV[p + 2]
    nodesAt = ARGV[p + 3]
    nodesNode = ARGV[p + 4]
    local count = tonumber(ARGV[p + 5])
    p = p + 6
    for _ = 1, count do
      fireOnce(mk, ARGV[p], ARGV[p + 1], ARGV[p + 2])
      p = p + 3
    end
    if count == max then
      more = 1
    end
    redis.call('ZREMRANGEBYSCORE', KEYS[mk], '-inf', '(' .. kept)
  else
    p = p + 1
  end

  redis.call('HSET', KEYS[15], ARGV[4], version .. ':' .. events .. ':' .. starts .. ':' .. nodesAt .. ':' .. nodesNode)
else
  countRates()
  p = p + 2
end

local subjects = tonumber(ARGV[p])
local fired = 0
for i = 1, subjects do
  if fired == max then
    break
  end
  local subject = ARGV[p + i]
  if not notify.heldBack(rule, subject) then
    deliveries[#deliveries + 1] = notify.reply(notify.fire(rule, subject, ends, cap, node))
    fired = fired + 1
  end
end
if fired == max then
  more = 1
end

return { 0, deliveries, more }
