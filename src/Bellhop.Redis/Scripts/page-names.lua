-- Reads one page of a sorted set of names that all score 0, which Redis keeps in the byte order of their UTF-8 text:
-- the members after the cursor, at most the count given. The store never sends ZRANGEBYLEX, whose ranges Redis-compatible
-- servers do not all read alike, so the page's start is found by rank: a binary search over the set's ranks, each step
-- one ZRANGE of a single member compared with the cursor byte by byte, as Lua's own comparison of strings follows the
-- server's locale. One script, so the search and the read see one state of the set.
-- KEYS[1] the set.
-- ARGV[1] the call's time; ARGV[2] the cursor, '' for the first page, which every name follows; ARGV[3] the most
-- members to read.
-- Returns the members, in byte order.

-- Whether text a sorts before text b, by byte.
local function before(a, b)
  local n = math.min(#a, #b)
  for i = 1, n do
    local x, y = string.byte(a, i), string.byte(b, i)
    if x ~= y then
      return x < y
    end
  end
  return #a < #b
end

local cursor = ARGV[2]
local first, last = 0, redis.call('ZCARD', KEYS[1])
if cursor ~= '' then
  -- The search halves the ranks each step, so it takes at most as many steps as the count of ranks has bits.
  while first < last do
    local middle = math.floor((first + last) / 2)
    if before(cursor, redis.call('ZRANGE', KEYS[1], middle, middle)[1]) then
      last = middle
    else
      first = middle + 1
    end
  end
end

return redis.call('ZRANGE', KEYS[1], first, first + tonumber(ARGV[3]) - 1)
