-- wrong: writes down that it was accepted
-- noticed by: quick storm
insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, instead_of)
values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at, 'accepted', @instead_of)
