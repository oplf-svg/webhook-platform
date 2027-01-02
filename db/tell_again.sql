-- It was not taken. It waits for @delay, or is set aside when its tries are used up.
update outbox
   set state  = case when attempts >= @max_attempts then 'aside' else 'waiting' end,
       token  = null,
       reason = @reason,
       aside_at = case when attempts >= @max_attempts then now() end,
       due_at = now() + @delay
 where id = @id and state = 'waiting' and token = @token
returning state
