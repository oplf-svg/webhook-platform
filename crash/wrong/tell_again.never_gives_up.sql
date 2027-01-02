-- wrong: lets a telling wait for ever, whatever its tries
-- noticed by: quick
update outbox
   set state  = case when attempts >= @max_attempts + 1000 then 'aside' else 'waiting' end,
       token  = null,
       reason = @reason,
       aside_at = case when attempts >= @max_attempts + 1000 then now() end,
       due_at = now() + @delay
 where id = @id and state = 'waiting' and token = @token
returning state
