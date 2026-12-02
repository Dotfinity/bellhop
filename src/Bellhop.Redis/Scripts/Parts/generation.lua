-- Part of the scripts that read the namespace's generation marker, which reveals a flush or a rollback of the server:
-- the claim, lease-renewal, run-ending and recurring scripts begin with it, before their own effect, and so does the
-- generation script. The generation hash holds 'marker', a value from the server's clock that only moves forward,
-- 'reconciling', equal to the marker while that value is being reconciled, and 'last-reset', when it was last replaced.
-- A caller passes its arguments last: the KEYS position of the generation hash, the KEYS position of the reset record,
-- the last marker value its node saw ('' for none) and '1' when the node runs the worker ('' otherwise). Only a worker
-- writes the marker, in the same step as the read that finds it missing or older than the value it saw; a replacement
-- also records the reset as unacknowledged, so a reply lost after the script ran cannot hide it.

local generation = {}

local function genInt(n)
  return string.format('%.0f', n)
end

-- Reads the marker, replacing a missing or older one for a worker. Returns {marker, reconciling, last-reset, wrote},
-- each '' when absent; wrote is 'initialised' for the first marker of a node that saw none (the lowest value, 0),
-- 'reset' for a marker replaced by the call's time, or by one more than the value seen when the server's clock is
-- behind it, and '' when nothing was written. Only 'reset' writes the reset record: one per namespace, which a later
-- reset overwrites, unacknowledged again.
function generation.read()
  local gk = tonumber(ARGV[#ARGV - 3])
  local rk = tonumber(ARGV[#ARGV - 2])
  local seen = ARGV[#ARGV - 1]
  local fields = redis.call('HMGET', KEYS[gk], 'marker', 'reconciling', 'last-reset')
  local marker = fields[1]
  if ARGV[#ARGV] == '1' then
    if not marker and seen == '' then
      redis.call('HSET', KEYS[gk], 'marker', '0', 'reconciling', '0', 'last-reset', ARGV[1])
      return { '0', '0', ARGV[1], 'initialised' }
    end
    if not marker or (seen ~= '' and tonumber(marker) < tonumber(seen)) then
      local value = tonumber(ARGV[1])
      if value <= tonumber(seen) then
        value = tonumber(seen) + 1
      end
      value = genInt(value)
      redis.call('HSET', KEYS[gk], 'marker', value, 'reconciling', value, 'last-reset', value)
      redis.call('HSET', KEYS[rk], 'state', 'unacknowledged', 'reset', value)
      redis.call('HDEL', KEYS[rk], 'acknowledged-at')
      return { value, value, value, 'reset' }
    end
  end
  return { marker or '', fields[2] or '', fields[3] or '', '' }
end

-- Whether the marker a read returned is missing or flagged as reconciling: claims and recurring occurrences wait.
function generation.paused(g)
  return g[1] == '' or g[2] == g[1]
end

-- Whether the store was reset since a run's claim, judged on the read g of this call (which may itself have written):
-- the marker is missing or flagged; this read replaced or initialised it; it is older than claimMarker, the marker the
-- claim read; its last reset is later than claimLastReset, the one the claim read ('' for none, which any last reset is
-- later than); or learned is '1', as the node passes when it detected, joined or initialised a reconciliation since the
-- claim. A claim always read a marker, as a claim waits while it is missing; an unknown claimMarker ('') is not compared.
function generation.resetSince(g, claimMarker, claimLastReset, learned)
  if g[4] ~= '' or generation.paused(g) or learned == '1' then
    return true
  end
  if claimMarker ~= '' and tonumber(g[1]) < tonumber(claimMarker) then
    return true
  end
  return g[3] ~= '' and (claimLastReset == '' or tonumber(g[3]) > tonumber(claimLastReset))
end
