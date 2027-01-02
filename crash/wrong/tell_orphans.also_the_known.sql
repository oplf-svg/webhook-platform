-- wrong: sets aside what this program can send
-- noticed by: quick
with idle as (
  select o.id from outbox o
   where o.state = 'waiting' and (o.feed <> all(@known) or true) and o.due_at <= now() - @patience
     and not exists (select from outbox s where s.feed = o.feed and s.state = 'waiting' and s.due_at > now())
   limit 1000
   for update skip locked
)
update outbox o
   set state = 'aside', aside_at = now(), token = null, reason = @reason
  from idle where o.id = idle.id
returning o.feed, o.event_id, o.attempts, o.reason
