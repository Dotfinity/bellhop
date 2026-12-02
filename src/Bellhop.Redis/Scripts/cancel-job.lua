-- Cancels a job for an application or operator, as Parts/cancel.lua cancels one: at once, resolving its awaiting
-- continuations and moving its batch (Parts/resolve.lua), unless it is processing, when its cancellation is recorded as
-- requested, or finished, when it is left as it is.
-- KEYS: at the positions the arguments give.
-- ARGV[1] the call's time; ARGV[2] the ARGV position of the job's cancel record (Parts/cancel.lua); ARGV[3] the end of
-- the Cancelled transition, after the state it came from; ARGV[4] the ARGV position of the resolution block.
-- Returns nil when there is no such job; 'STALE', having changed nothing, when the continuations or batches the store
-- read have changed; otherwise {the state it was in, 1 when the call changed it or 0, its fields and values as the call
-- left it, {the jobs, the batches} the cancellation resolved}.

resolve.read(tonumber(ARGV[4]))
if not resolve.verify() then
  return 'STALE'
end

local reply = cancel.job(cancel.read(tonumber(ARGV[2])), ARGV[3])
resolve.publish()
return reply
