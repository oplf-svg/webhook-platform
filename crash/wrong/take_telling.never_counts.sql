-- wrong: does not count the try, and a telling is tried for ever
-- noticed by: quick
with next as (
  select id from outbox
   where feed = @feed and state = 'waiting' and due_at <= now() and attempts < @max_attempts
   order by due_at
   limit 1
   for update skip locked
)
update outbox o
   set token = @token, due_at = now() + @lease
  from next where o.id = next.id
returning o.id, o.event_id, o.body, o.attempts
