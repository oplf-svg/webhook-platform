-- wrong: leaves a telling with no try left where it is, in silence
-- noticed by: quick
with used_up as (
  select id from outbox
   where feed = @feed and state = 'waiting' and attempts >= @max_attempts + 1000 and due_at <= now()
   for update skip locked
)
update outbox o
   set state = 'aside', aside_at = now(), token = null,
       reason = 'no try is left, and its last sender said nothing'
  from used_up where o.id = used_up.id
returning o.event_id, o.attempts, o.reason
