-- Records a namespace in the store-wide register of namespaces, which the alert rules read every namespace from.
-- KEYS[1] the register of namespaces.
-- ARGV[1] the call's time; ARGV[2] the namespace.
-- Returns 1.

redis.call('SADD', KEYS[1], ARGV[2])
return 1
