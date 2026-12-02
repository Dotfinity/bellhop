# Redis key layout

**Layout version 1**

This page is the contract between the Redis store (the Bellhop.Redis package) and the data it keeps on the server: every key the store writes, its Redis type and what it holds, the rules every script of the store follows, and the commands the store sends. Operators read it to inspect, back up or migrate a store; the store's tests check it, so a key the page does not list fails them.

The layout has a version, which is the Redis store's schema version. The store keeps it in the `layout` field of the store hash (below). When a node starts with `Bellhop:AutoMigrate` on, its default, it records the version it expects, and migrates an older one; with it off, a layout more than one version behind fails the start with a message that points here, and so does a layout newer than the node knows. Until the first release of Bellhop.Redis, the layout-1 rows of the job lifecycle structures may still be refined by the changes that first write them; after it, a change to a row is a new layout version.

## Composing a key

Every key is the prefix, a hash tag in braces, a colon and the rest:

```
<prefix>{<namespace>}:<rest>     a key of one namespace
<prefix>{_shared}:<rest>         a store-wide key, of no namespace
```

- `<prefix>` is `RedisStoreOptions.KeyPrefix`, `bellhop:` by default: 1 to 64 printable ASCII characters with no space and no brace. Applications with different prefixes on one server do not see each other's keys.
- `<namespace>` is the node's `Bellhop:Namespace`, `default` by default. Redis Cluster hashes a key by the text in its first braces, so all keys of a namespace are in one hash slot, and one script may touch any of them. Two namespaces have two tags, so their keys never meet.
- `_shared` is the tag of the store-wide keys. A namespace starts with a letter, so `_shared` is never one.
- Every other part of a key name, such as a queue name, a node id, a job name, a tag, a unique key or a recurring job name, is encoded before it goes into the name: `%` becomes `%25`, `:` becomes `%3A`, `{` becomes `%7B` and `}` becomes `%7D`, and nothing else changes. A part then never holds a colon or a brace, so two parts cannot run into each other (a queue `a:working:b` is not the working list of queue `a`) and no part changes the hash tag. A namespace and a job id need no encoding, as they hold none of these characters. In the table below, a placeholder other than `<prefix>` stands for the encoded part.

The store uses database 0 only. A connection string that names another default database fails the host's start; on a multiplexer the application shares with the store, the store uses database 0 whatever its default. The store never sends SELECT. When an application shares its multiplexer with the store and uses another database on it, StackExchange.Redis itself sends SELECT on that connection to switch between the application's database and database 0 around the store's commands.

## Keys

Times are whole microseconds since the Unix epoch, from the server's clock. A sorted-set score that is a time is exact: such numbers stay below 2^53. Every member of a set, sorted set or list below is a job id, except in the node registry, whose members are node ids. Placeholders are in angle brackets; the only braces are the hash tag's.

| Pattern | Type | Score or value | Written by |
|---|---|---|---|
| `<prefix>{<namespace>}:job:<id>` | hash | one job: its fields, laid out by the job lifecycle scripts | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:ready` | list | ids of the queue's jobs ready to claim | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:working:<node>` | list | ids a node claimed from the queue | claim scripts |
| `<prefix>{<namespace>}:scheduled` | sorted set | score: the job's due time | job lifecycle scripts |
| `<prefix>{<namespace>}:retry` | sorted set | score: the time of the job's next attempt | job lifecycle scripts |
| `<prefix>{<namespace>}:leases` | sorted set | score: the deadline of the job's lease | claim and lease scripts |
| `<prefix>{<namespace>}:state:<state>` | sorted set | index of the jobs in the state; score: the job's creation time | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:jobs` | sorted set | index of the queue's jobs; score: the job's creation time | job lifecycle scripts |
| `<prefix>{<namespace>}:name:<name>:jobs` | sorted set | index of the jobs of a job name; score: the job's creation time | job lifecycle scripts |
| `<prefix>{<namespace>}:tag:<tag>` | set | ids of the jobs with the tag | job lifecycle scripts |
| `<prefix>{<namespace>}:recurring:<name>` | hash | one recurring job's definition | recurring job scripts |
| `<prefix>{<namespace>}:recurring` | sorted set | members: recurring job names; score: the job's NextRunAt | recurring job scripts |
| `<prefix>{<namespace>}:nodes` | sorted set | members: node ids; score: the node's last heartbeat | heartbeat scripts |
| `<prefix>{<namespace>}:unique:<key>` | string | the id of the job that holds the unique key; written only with SET NX PX | job lifecycle scripts |
| `<prefix>{<namespace>}:generation` | hash | fields `marker` (a forward-only value from the server's clock), `reconciling` (the marker being reconciled, absent otherwise) and `last-reset` (a time); one in every hash tag the claim scripts use | generation scripts |
| `<prefix>{<namespace>}:reset` | hash | the unacknowledged-reset record | generation scripts |
| `<prefix>{_shared}:store` | hash | field `layout`: the layout version, as a decimal string | the migrate-layout script |
| `<prefix>{_shared}:migration-lock` | string | the token of the node migrating the layout; set with SET NX PX 30000 | the migrating node; deleted by the release-migration-lock script |
| `<prefix>{_shared}:concurrency:<key>` | string | the number of running jobs of the concurrency key, an integer changed only inside scripts; shared by every namespace | claim and completion scripts |

Keys are created when they are first written: a store on layout version 1 with no job holds the store hash only.

## Script rules

Every script of the store is a file under `src/Bellhop.Redis/Scripts`, embedded in the assembly, and follows these rules.

- **Time from the caller.** ARGV[1] is the time of the store call, read with one TIME from the server that runs the script, as a decimal string of microseconds. A script never calls TIME and never uses a node's clock, so it is deterministic: run twice on the same data with the same KEYS and ARGV, it makes the same writes and returns the same reply.
- **Declared keys.** Every key a script reads or writes is in its KEYS, and all KEYS of one call share one hash tag. A script builds no key name of its own, so the store reads what it needs to name a call's keys first, and the script checks that what it was given still holds.
- **Spanning the shared tag.** A script that must check or change store-wide state atomically with a namespace's keys, such as a claim that counts a concurrency key's running jobs across every namespace, is declared to span the shared tag where the store loads it: its KEYS hold one namespace's keys and `{_shared}` keys, two hash tags, and no other script's may. On a single primary such a call is atomic like any other. On Redis Cluster the two tags are two slots, so these scripts are cross-slot there until Cluster support decides between giving a store one tag on Cluster, which needs no script change as every key is declared, and splitting them with a reservation protocol.
- **Loading.** The store calls a script with EVALSHA and the SHA1 of its source. When the server answers NOSCRIPT, after a restart, a failover or SCRIPT FLUSH, the store sends EVAL with the source, which caches it on that server again, and goes back to EVALSHA on the next call.
- **Lua.** The common subset of Lua 5.1 and 5.4: no `bit`, `cjson`, `cmsgpack`, `redis.replicate_commands` or `redis.setresp`, no `unpack` or `table.unpack`, `setfenv`, `getfenv`, `loadstring` or `load`, no `goto`, `//`, bitwise operators, `utf8` or `string.pack`. A command name is a string literal in `redis.call('NAME', ...)` or `redis.pcall`.
- **Numbers as strings.** Every number passed to a script is a decimal string in ARGV, and a script stores and returns numbers as decimal integer strings, never floats: Lua 5.1 and 5.4 print a float differently.
- **Short.** A call touches a bounded number of entries, never one proportional to the store's size: no loop over a whole set or list, and a loop is bounded by a count passed in ARGV, at most 500.

## Commands

The store sends only these commands, directly or inside its scripts, on database 0:

| Kind | Commands |
|---|---|
| Strings | SET with NX and PX only, GET, DEL, INCR, DECR, EXPIRE, PTTL |
| Hashes | HSET, HGET, HMGET, HGETALL, HINCRBY, HDEL, and EXPIRE of a whole hash |
| Lists | LPUSH, RPUSH, RPOP, LMOVE, BLMOVE, LREM, LRANGE, LLEN |
| Sorted sets | ZADD, ZREM, ZSCORE, ZCARD, ZRANGEBYSCORE with LIMIT, ZRANGE with BYSCORE, REV and LIMIT, ZREMRANGEBYSCORE, ZPOPMIN, ZRANK |
| Sets | SADD, SREM, SMEMBERS, SISMEMBER |
| Pub/sub | PUBLISH, SUBSCRIBE |
| Scripts and transactions | EVAL, EVALSHA, SCRIPT LOAD, MULTI and EXEC with no EVAL or EVALSHA between them |
| Server | TIME, once per store call; HELLO and INFO, for detecting the server |

StackExchange.Redis also sends commands of its own when it connects, to keep the connection alive and to discover the topology: AUTH, HELLO, CLIENT SETNAME, CLIENT SETINFO, CLIENT ID, PING, ECHO, INFO, CONFIG GET, CLUSTER NODES, CLUSTER SLOTS, CLUSTER SHARDS, SENTINEL, ROLE, SUBSCRIBE to its own configuration channel and UNSUBSCRIBE, GET of its tie-breaker key, and QUIT. The store's own code sends none of them but TIME.

The store never uses modules, FUNCTION or FCALL, Streams, keyspace notifications, hash-field expiry (HEXPIRE and its family), CLIENT TRACKING, KEYS, ZRANGEBYLEX, SELECT, WAIT, MSET, or any command only Redis 8 has, so it runs on Redis 7.2, Valkey and other Redis-compatible servers with no module loaded.

## The migration lock

A node migrates the layout while it holds `<prefix>{_shared}:migration-lock`, which it sets to a token of its own with SET NX PX 30000. While another node holds the lock, the node logs `LayoutMigrationLockWaiting` (event 4300) once and tries again every 200 ms; once it has the lock, it reads the stored version again and applies only what is still missing. Each migration's script records its version only while the lock still holds the node's token, so a node that held the lock past its expiry writes nothing, and its start fails; the next start migrates. The node releases the lock with a script that deletes it only while it holds the node's token, also when its migration failed or was cancelled; when the release itself fails, the node logs `LayoutMigrationLockNotReleased` (event 4301) and the lock expires on its own. A node that dies holding the lock leaves it for at most 30 seconds.

## Migrating by hand

With `Bellhop:AutoMigrate` off, an operator records each layout version from the stored one up to the expected one, in order, while no node is migrating. Replace `bellhop:` with the store's prefix; a store with no `layout` field is at version 0.

| Version | What it changes | Command |
|---|---|---|
| 1 | records layout version 1; its keys are created as they are first written | `HSET bellhop:{_shared}:store layout 1` |

For example, on the default prefix:

```
HGET bellhop:{_shared}:store layout
HSET bellhop:{_shared}:store layout 1
```
