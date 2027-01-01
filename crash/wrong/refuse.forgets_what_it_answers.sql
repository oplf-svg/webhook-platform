-- wrong: forgets which order it answers
-- noticed by: quick steps:test_stock_18_two storm
insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, offered, instead_of)
values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at, @verdict, @offered, null)
