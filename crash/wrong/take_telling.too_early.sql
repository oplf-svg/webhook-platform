-- wrong: takes a telling before its time has come
-- noticed by: quick
with next as (
  select id from outbox
   where feed = @feed and state = 'waiting' and attempts < @max_attempts
   order by due_at
   limit 1
   for update skip locked
)
update outbox o
   set token = @token, attempts = o.attempts + 1, due_at = now() + @lease
  from next where o.id = next.id
returning o.id, o.event_id, o.body, o.attempts
