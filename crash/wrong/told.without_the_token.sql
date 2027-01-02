-- wrong: marks it as told for a sender that lost it
-- noticed by: quick
update outbox
   set state = 'told', told_at = now(), token = null, reason = null
 where id = @id and state = 'waiting' and @token is not null
