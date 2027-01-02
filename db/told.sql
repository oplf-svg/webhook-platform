update outbox
   set state = 'told', told_at = now(), token = null, reason = null
 where id = @id and state = 'waiting' and token = @token
