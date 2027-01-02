-- Changes nothing, and fails if the table, one of its columns or one of the app's rights on it is missing.
insert into outbox (feed, shop, event_id, number, body) select '', '', '', '', ''::bytea where false;
update outbox set state = state, attempts = attempts, due_at = due_at, token = token, reason = reason, told_at = told_at, aside_at = aside_at where false
