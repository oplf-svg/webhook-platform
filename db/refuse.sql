-- The order of a buyer who cannot have it. It has been decided like any other, and is in no total.
insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, offered, instead_of)
values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at, @verdict, @offered, @instead_of)
