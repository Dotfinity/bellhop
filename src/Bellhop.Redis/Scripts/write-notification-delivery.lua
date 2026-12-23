-- Writes a notification delivery (Parts/notify.lua): updates a pending one; ends the rule cooldowns that ended, with
-- their digests; or creates a test delivery for a published rule. Every write but the test's lands only while the token
-- holds the lease unexpired, checked in the same step.
-- KEYS[1] to KEYS[14] as Parts/notify.lua lays them out.
-- ARGV[1] the call's time; ARGV[2] 'update', 'digests' or 'test'; ARGV[3] the token, or for 'test' the
-- requesting node.
-- 'update': ARGV[4] the id, ARGV[5] the state, ARGV[6] the attempts, ARGV[7] the next attempt for a pending one,
-- ARGV[8] '1' with an error, ARGV[9] the error.
-- 'digests': ARGV[4] the digests' subject, ARGV[5] the most rule cooldowns and subject cooldowns to look at.
-- 'test': ARGV[4] the rule, ARGV[5] the test deliveries' subject.
-- Returns nil, having changed nothing, when the token does not hold the lease, the delivery to update is unknown or not
-- pending, or no published rule has the test's name; otherwise the delivery, or for 'digests' the digests, each as
-- notify.reply gives it.

local mode = ARGV[2]

if mode == 'test' then
  local rule = ARGV[4]
  if not redis.call('HGET', KEYS[14], 'name:' .. rule) then
    return nil
  end
  local pending = redis.call('HGET', KEYS[9], rule)
  if pending then
    local d = notify.delivery(pending)
    if d and d[1] == '0' then
      return notify.reply(pending)
    end
  end
  local id = notify.create(rule, ARGV[5], '0', 't', ARGV[3], '')
  redis.call('HSET', KEYS[9], rule, id)
  return notify.reply(id)
end

local node = notify.holder(ARGV[3])
if not node then
  return nil
end

if mode == 'update' then
  local id = ARGV[4]
  local d = notify.delivery(id)
  if not d or d[1] ~= '0' then
    return nil
  end
  notify.update(id, d, ARGV[5], ARGV[6], node, ARGV[7], ARGV[8] == '1', ARGV[9])
  return notify.reply(id)
end

return notify.digests(ARGV[4], node, tonumber(ARGV[5]))
