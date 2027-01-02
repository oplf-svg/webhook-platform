-- wrong: takes the offer away from the order that it answers
-- noticed by: quick
with answered as (
  update orders set verdict = 'sold_out', offered = null
   where shop = @shop and feed = @feed and number = @instead_of
)
insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, offered, instead_of)
values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at, @verdict, @offered, @instead_of)
