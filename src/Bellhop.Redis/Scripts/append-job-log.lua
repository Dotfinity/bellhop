-- Appends lines a run logged to its job's captured log while the run holds the job: each line while the log's size plus
-- the line's stays within the limit; the first that does not fit, and every line after it, is dropped and the log is
-- marked truncated, as it is when the writer dropped lines itself. A marked log stores nothing more. A log written to a
-- job whose hash expires gets the same expiry.
-- KEYS[1] the job's hash, KEYS[2] its log.
-- ARGV[1] the call's time; ARGV[2] the lease token of the run; ARGV[3] the log's limit, in bytes; ARGV[4] '1' when the
-- writer dropped lines after these; ARGV[5] the number of lines, at most 500; then each line's size, in bytes, and the
-- line as the log keeps it.
-- Returns 'NOTHELD' when the run does not hold the job, changing nothing; 'TRUNCATED' when the log is marked, whether
-- this call marked it or it already was; 'APPENDED' otherwise.

local function int(n)
  return string.format('%.0f', n)
end

local mark = 'truncated'
local fields = redis.call('HMGET', KEYS[1], 'state', 'lease-token', 'log-size')
if fields[1] ~= '2' or fields[2] ~= ARGV[2] then
  return 'NOTHELD'
end

if redis.call('LRANGE', KEYS[2], -1, -1)[1] == mark then
  return 'TRUNCATED'
end

local size = tonumber(fields[3] or '0')
local limit = tonumber(ARGV[3])
local count = tonumber(ARGV[5])
local cut = ARGV[4] == '1'
local written = false
local a = 6
for _ = 1, count do
  local lineSize = tonumber(ARGV[a])
  if size + lineSize > limit then
    cut = true
    break
  end
  redis.call('RPUSH', KEYS[2], ARGV[a + 1])
  size = size + lineSize
  written = true
  a = a + 2
end

if cut then
  redis.call('RPUSH', KEYS[2], mark)
end
if written then
  redis.call('HSET', KEYS[1], 'log-size', int(size))
end
if written or cut then
  -- A running job's hash has no expiry, so this holds only for a hash given one by hand; the log never outlives it.
  local ttl = redis.call('PTTL', KEYS[1])
  if ttl > 0 then
    redis.call('EXPIRE', KEYS[2], int(math.ceil(ttl / 1000)))
  end
end

if cut then
  return 'TRUNCATED'
end
return 'APPENDED'
