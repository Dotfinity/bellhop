-- Part of the notification scripts: the lease check, the deliveries, and the cooldowns that decide a rule's firing.
-- Every notification script but the lease's takes these fourteen store-wide keys first: KEYS[1] the notifications hash
-- (the lease's token, node and expiry, and the counters), KEYS[2] the deliveries hash, KEYS[3] the deliveries by id,
-- KEYS[4] to KEYS[7] the deliveries by state (Pending, Sent, Suppressed, Failed), KEYS[8] the due deliveries, KEYS[9]
-- the pending test delivery of each rule, KEYS[10] and KEYS[11] the subject cooldowns and their ends, KEYS[12] and
-- KEYS[13] the rule cooldowns and their ends, and KEYS[14] the published rules.
-- A delivery is the field of its id, zero-padded to 19 digits, in the deliveries hash: its state (0 Pending, 1 Sent,
-- 2 Suppressed, 3 Failed), attempts, creation, last write and next attempt times, its flags ('t' a test, 'd' a digest,
-- 'c' suppressed by the cap) and the rule cooldown it was created Pending in, or '', separated by colons; beside it the
-- fields <id>:rule, <id>:subject, <id>:node, <id>:error and, for a digest, <id>:digest, packed.
-- A subject cooldown is the field of its rule and subject, separated by a NUL, in the subject cooldowns hash: the
-- delivery that opened it and its end. A rule cooldown is the field of its id in the rule cooldowns hash: its end, the
-- deliveries created Pending in it, those of them still pending, the deliveries its cap suppressed and their distinct
-- subjects, separated by colons; beside it <cid>:rule, <cid>:s:<n> (the n-th distinct subject the cap suppressed) and
-- <cid>:c:<subject> (that subject's n); and rule:<rule> names the rule's latest one. No stored text holds a NUL.

local notify = { sep = string.char(0) }

local function notifyInt(n)
  return string.format('%.0f', n)
end

-- A text packed as the store's RedisText.Pack packs one: its length as .NET counts it, in UTF-16 code units, a colon
-- and the text. That is a unit per byte that begins a character, and one more per four-byte character.
local function notifyPack(text)
  local _, continuing = string.gsub(text, '[\128-\191]', '')
  local _, astral = string.gsub(text, '[\240-\247]', '')
  return notifyInt(#text - continuing + astral) .. ':' .. text
end

-- The parts of a record, split at its colons.
local function notifySplit(text)
  local parts = {}
  for part in string.gmatch(text .. ':', '([^:]*):') do
    parts[#parts + 1] = part
  end
  return parts
end

-- The node holding the lease under the token, unexpired at the call's time; nil otherwise.
function notify.holder(token)
  local lease = redis.call('HMGET', KEYS[1], 'token', 'node', 'expires')
  if lease[1] and lease[1] == token and tonumber(lease[3]) >= tonumber(ARGV[1]) then
    return lease[2]
  end
  return nil
end

-- The parts of a delivery's record, or nil when there is none.
function notify.delivery(id)
  local record = redis.call('HGET', KEYS[2], id)
  if not record then
    return nil
  end
  return notifySplit(record)
end

-- Creates a delivery at the call's time, due at once, with no attempts; returns its id.
function notify.create(rule, subject, state, flags, node, cid)
  local now = ARGV[1]
  local id = string.format('%019d', redis.call('HINCRBY', KEYS[1], 'deliveries', 1))
  redis.call('HSET', KEYS[2], id, state .. ':0:' .. now .. ':' .. now .. ':' .. now .. ':' .. flags .. ':' .. cid,
    id .. ':rule', rule, id .. ':subject', subject, id .. ':node', node)
  local sk = 4 + tonumber(state)
  redis.call('ZADD', KEYS[3], id, id)
  redis.call('ZADD', KEYS[sk], id, id)
  if state == '0' then
    redis.call('ZADD', KEYS[8], now, id)
  end
  return id
end

-- A delivery as the store reads it: its id, record, rule, subject, node, error and digest.
function notify.reply(id)
  local f = redis.call('HMGET', KEYS[2], id, id .. ':rule', id .. ':subject', id .. ':node', id .. ':error', id .. ':digest')
  return { id, f[1], f[2], f[3], f[4], f[5], f[6] }
end

-- Whether the subject cooldown in the field given is open: its opener is pending, or sent and its end is after now.
function notify.subjectOpen(field)
  local entry = redis.call('HGET', KEYS[10], field)
  if not entry then
    return false
  end
  local opener, ends = string.match(entry, '^(%d+):(%d+)$')
  local d = notify.delivery(opener)
  if not d then
    return false
  end
  return d[1] == '0' or (d[1] == '1' and tonumber(ARGV[1]) < tonumber(ends))
end

-- The rule's latest rule cooldown while it is open, its end after now or a delivery created Pending in it still
-- pending: its id and its record's parts; nil otherwise.
function notify.ruleCooldown(rule)
  local cid = redis.call('HGET', KEYS[12], 'rule:' .. rule)
  if not cid then
    return nil
  end
  local record = redis.call('HGET', KEYS[12], cid)
  if not record then
    return nil
  end
  local c = notifySplit(record)
  if tonumber(ARGV[1]) < tonumber(c[1]) or tonumber(c[3]) > 0 then
    return cid, c
  end
  return nil
end

local function notifyWriteCooldown(cid, c)
  redis.call('HSET', KEYS[12], cid, c[1] .. ':' .. c[2] .. ':' .. c[3] .. ':' .. c[4] .. ':' .. c[5])
end

-- Whether a condition records nothing for the subject now: its subject cooldown is open, or the cap already
-- suppressed it in the rule's open rule cooldown.
function notify.heldBack(rule, subject)
  if notify.subjectOpen(rule .. notify.sep .. subject) then
    return true
  end
  local cid = notify.ruleCooldown(rule)
  return cid ~= nil and redis.call('HGET', KEYS[12], cid .. ':c:' .. subject) ~= false
end

-- Creates the delivery of a rule's firing for a subject: Suppressed as a duplicate while the subject cooldown is open,
-- else Suppressed by the cap while the rule's open rule cooldown holds cap deliveries created Pending, else Pending,
-- opening the subject cooldown until now plus the cooldown and, when none is open, a rule cooldown of that length.
-- The cooldown's end is given, as the store checks it is a time it can keep. Returns the delivery's id.
function notify.fire(rule, subject, ends, cap, node)
  local cid, c = notify.ruleCooldown(rule)
  local field = rule .. notify.sep .. subject
  local duplicate = notify.subjectOpen(field)
  local capped = not duplicate and cid ~= nil and tonumber(c[2]) >= cap
  if duplicate then
    return notify.create(rule, subject, '2', '', node, '')
  end
  if capped then
    local id = notify.create(rule, subject, '2', 'c', node, '')
    c[4] = notifyInt(tonumber(c[4]) + 1)
    if not redis.call('HGET', KEYS[12], cid .. ':c:' .. subject) then
      c[5] = notifyInt(tonumber(c[5]) + 1)
      redis.call('HSET', KEYS[12], cid .. ':c:' .. subject, c[5], cid .. ':s:' .. c[5], subject)
    end
    notifyWriteCooldown(cid, c)
    return id
  end
  if not cid then
    cid = notifyInt(redis.call('HINCRBY', KEYS[1], 'cooldowns', 1))
    c = { ends, '0', '0', '0', '0' }
    redis.call('HSET', KEYS[12], 'rule:' .. rule, cid, cid .. ':rule', rule)
    redis.call('ZADD', KEYS[13], ends, cid)
  end
  c[2] = notifyInt(tonumber(c[2]) + 1)
  c[3] = notifyInt(tonumber(c[3]) + 1)
  notifyWriteCooldown(cid, c)
  local id = notify.create(rule, subject, '0', '', node, cid)
  redis.call('HSET', KEYS[10], field, id .. ':' .. ends)
  redis.call('ZADD', KEYS[11], ends, field)
  return id
end

-- Writes the state, attempts and node of a pending delivery, and its next attempt and error when given; a delivery
-- that leaves Pending no longer holds its rule cooldown open.
function notify.update(id, d, state, attempts, node, next, hasError, error)
  local now = ARGV[1]
  if state ~= '0' then
    next = d[5]
  end
  redis.call('HSET', KEYS[2], id, state .. ':' .. attempts .. ':' .. d[3] .. ':' .. now .. ':' .. next .. ':' .. d[6] .. ':' .. d[7], id .. ':node', node)
  if hasError then
    redis.call('HSET', KEYS[2], id .. ':error', error)
  end
  if state == '0' then
    redis.call('ZADD', KEYS[8], next, id)
    return
  end
  local sk = 4 + tonumber(state)
  redis.call('ZREM', KEYS[4], id)
  redis.call('ZADD', KEYS[sk], id, id)
  redis.call('ZREM', KEYS[8], id)
  if d[7] ~= '' then
    local record = redis.call('HGET', KEYS[12], d[7])
    if record then
      local c = notifySplit(record)
      c[3] = notifyInt(tonumber(c[3]) - 1)
      notifyWriteCooldown(d[7], c)
    end
  end
end

-- Ends up to max of the rule cooldowns whose end is at or before now and in which no delivery created Pending is still
-- pending, in the order they were opened, creating for each in which the cap suppressed deliveries one pending digest
-- with the subject given; then drops up to max of the subject cooldowns past their end that are closed. Returns the
-- digests.
function notify.digests(subject, node, max)
  local now = ARGV[1]
  local ended = redis.call('ZRANGEBYSCORE', KEYS[13], '-inf', now, 'LIMIT', 0, max)
  table.sort(ended, function(a, b)
    return tonumber(a) < tonumber(b)
  end)
  local digests = {}
  for _, cid in ipairs(ended) do
    local record = redis.call('HGET', KEYS[12], cid)
    local c = record and notifySplit(record)
    if not c or tonumber(c[3]) == 0 then
      local rule = redis.call('HGET', KEYS[12], cid .. ':rule')
      local subjects = c and tonumber(c[5]) or 0
      if c and rule and tonumber(c[4]) > 0 then
        local listed = { notifyPack(c[4]), notifyPack(c[5]) }
        for n = 1, math.min(subjects, 100) do
          listed[n + 2] = notifyPack(redis.call('HGET', KEYS[12], cid .. ':s:' .. n))
        end
        local id = notify.create(rule, subject, '0', 'd', node, '')
        redis.call('HSET', KEYS[2], id .. ':digest', table.concat(listed))
        digests[#digests + 1] = notify.reply(id)
      end
      for n = 1, subjects do
        local capped = redis.call('HGET', KEYS[12], cid .. ':s:' .. n)
        redis.call('HDEL', KEYS[12], cid .. ':s:' .. n)
        if capped then
          redis.call('HDEL', KEYS[12], cid .. ':c:' .. capped)
        end
      end
      redis.call('HDEL', KEYS[12], cid, cid .. ':rule')
      if rule and redis.call('HGET', KEYS[12], 'rule:' .. rule) == cid then
        redis.call('HDEL', KEYS[12], 'rule:' .. rule)
      end
      redis.call('ZREM', KEYS[13], cid)
    end
  end

  -- A closed subject cooldown decides as none does; one whose opener is still pending stays.
  local past = redis.call('ZRANGEBYSCORE', KEYS[11], '-inf', now, 'LIMIT', 0, max)
  for _, field in ipairs(past) do
    if not notify.subjectOpen(field) then
      redis.call('HDEL', KEYS[10], field)
      redis.call('ZREM', KEYS[11], field)
    end
  end
  return digests
end
