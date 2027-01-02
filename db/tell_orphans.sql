-- Sets aside what waits for a feed that this program has no receiver for, and that nobody has touched for @patience. A feed
-- of which somebody has a try in hand, or has just had a no, is left: another program, with another file, sends it.
with idle as (
  select o.id from outbox o
   where o.state = 'waiting' and o.feed <> all(@known) and o.due_at <= now() - @patience
     and not exists (select from outbox s where s.feed = o.feed and s.state = 'waiting' and s.due_at > now())
   limit 1000
   for update skip locked
)
update outbox o
   set state = 'aside', aside_at = now(), token = null, reason = @reason
  from idle where o.id = idle.id
returning o.feed, o.event_id, o.attempts, o.reason
