-- wrong: changes the order that it answers
-- noticed by: quick steps:test_stock_18_two
with answered as (
  update orders set verdict = 'sold_out', offered = null
   where shop = @shop and feed = @feed and number = @instead_of
),
placed as (
  insert into orders (shop, number, feed, event_id, sku, quantity, cents, placed_at, verdict, instead_of)
  values (@shop, @number, @feed, @event_id, @sku, @quantity, @cents, @placed_at, 'accepted', @instead_of)
  returning shop, cents
)
insert into totals as total (shop, orders, cents)
select shop, 1, cents from placed
on conflict (shop) do update
   set orders = total.orders + 1,
       cents  = total.cents + excluded.cents
