-- Keeps the namespace's reset record, which the generation part writes as unacknowledged in the same step as a marker's
-- replacement: 'check', by a worker node that remembers the reset it detected, writes the record again as
-- unacknowledged when it is missing or holds an older reset, as after a loss no node detected; 'acknowledge', by an
-- operator on the dashboard, records the reset the operator saw as acknowledged. One record per namespace: an
-- acknowledgement covers every reset recorded before it.
-- KEYS[1] the reset record.
-- ARGV[1] the call's time; ARGV[2] 'check' or 'acknowledge'; ARGV[3] the reset, as the marker value its replacement
-- wrote: the one the node remembers for 'check', the one the operator saw for 'acknowledge' ('' names none).
-- Returns {answer, state, reset, acknowledged-at}, the record's fields as the call read or left them, each '' when
-- absent. For 'check' the answer is 'rewritten' when it wrote the record again; 'acknowledged' when the record holds
-- that reset or a later one, acknowledged; 'unacknowledged' otherwise. For 'acknowledge' it is 'none' when there is no
-- record; 'other' when the record holds another reset; 'already' when it was acknowledged; 'acknowledged' when this
-- call acknowledged it, at the call's time.

local fields = redis.call('HMGET', KEYS[1], 'state', 'reset', 'acknowledged-at')
local state = fields[1] or ''
local reset = fields[2] or ''
local at = fields[3] or ''

if ARGV[2] == 'check' then
  if reset == '' or tonumber(reset) < tonumber(ARGV[3]) then
    redis.call('HSET', KEYS[1], 'state', 'unacknowledged', 'reset', ARGV[3])
    redis.call('HDEL', KEYS[1], 'acknowledged-at')
    return { 'rewritten', 'unacknowledged', ARGV[3], '' }
  end
  if state == 'acknowledged' then
    return { 'acknowledged', state, reset, at }
  end
  return { 'unacknowledged', state, reset, at }
end

if reset == '' then
  return { 'none', '', '', '' }
end
if reset ~= ARGV[3] then
  return { 'other', state, reset, at }
end
if state == 'acknowledged' then
  return { 'already', state, reset, at }
end
redis.call('HSET', KEYS[1], 'state', 'acknowledged', 'acknowledged-at', ARGV[1])
return { 'acknowledged', 'acknowledged', reset, ARGV[1] }
