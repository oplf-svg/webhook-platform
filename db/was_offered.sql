-- Whether the order that is named was refused with an offer, on this channel and for this item. An order never changes once it
-- is there, so nothing has to be locked.
select exists (
  select from orders
   where shop = @shop and feed = @feed and number = @instead_of and sku = @sku and verdict = 'not_enough'
)
