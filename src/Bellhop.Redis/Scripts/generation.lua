-- Reads the namespace's generation marker (Parts/generation.lua), and then, for 'advance', moves an unflagged marker
-- that still holds the value the node saw to the call's time, in a compare-and-set that leaves 'last-reset' as it is;
-- or, for 'clear', ends the reconciliation of a value: removes the flag while the marker still holds that value
-- flagged, and changes nothing when it holds another.
-- KEYS[1] the generation hash, KEYS[2] the reset record.
-- ARGV[1] the call's time; ARGV[2] 'read', 'advance' or 'clear'; ARGV[3] the value to advance from or to clear, or ''
-- for 'read'; then the generation part's arguments, the KEYS positions of the hash ('1') and the record ('2') first.
-- Returns {the generation read, as the part answers it, with the marker as the call left it; '1' when the call advanced
-- or cleared the marker, '0' otherwise}.

local g = generation.read()
local changed = '0'
if ARGV[2] == 'advance' then
  if g[1] == ARGV[3] and g[2] ~= g[1] and tonumber(ARGV[1]) > tonumber(g[1]) then
    redis.call('HSET', KEYS[1], 'marker', ARGV[1])
    g[1] = ARGV[1]
    changed = '1'
  end
elseif ARGV[2] == 'clear' then
  if g[1] == ARGV[3] and g[2] == ARGV[3] then
    redis.call('HDEL', KEYS[1], 'reconciling')
    g[2] = ''
    changed = '1'
  end
end

return { g, changed }
