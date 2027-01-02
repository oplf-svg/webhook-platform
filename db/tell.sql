-- What is to be told about a verdict, written in the transaction of that verdict. It is always written as waiting: the app may
-- not write it in another way. Who sends it, or that nobody does, is for later.
insert into outbox (feed, shop, event_id, number, body)
values (@feed, @shop, @event_id, @number, @body)
