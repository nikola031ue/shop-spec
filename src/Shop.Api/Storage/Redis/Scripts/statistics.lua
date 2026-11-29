-- Orders by state and the database's size at one moment (spec 006 FR-003). Every paid order has
-- exactly one recorded payment that isn't unmatched; every other order is waiting or expired.
-- INFO is read here because the client only sends it in admin mode, which the shop doesn't need.
-- KEYS[1] shop:orders  KEYS[2] shop:waiting  KEYS[3] shop:payments  KEYS[4] shop:payments-unmatched
-- Returns {waiting, paid, expired, bytes}: bytes of the append-only file, or used memory without one.
local function info(section, field)
  return tonumber(string.match(redis.call('INFO', section), field .. ':(%d+)'))
end
local waiting = redis.call('ZCARD', KEYS[2])
local paid = redis.call('ZCARD', KEYS[3]) - redis.call('ZCARD', KEYS[4])
local bytes
if info('persistence', 'aof_enabled') == 1 then
  bytes = info('persistence', 'aof_current_size')
else
  bytes = info('memory', 'used_memory')
end
return {waiting, paid, redis.call('ZCARD', KEYS[1]) - waiting - paid, bytes}
