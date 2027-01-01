-- wrong: takes only the first answer to an offer
-- noticed by: quick steps:test_stock_18_two
select exists (
  select from orders
   where shop = @shop and feed = @feed and number = @instead_of and sku = @sku and verdict = 'not_enough'
)
and not exists (
  select from orders
   where shop = @shop and feed = @feed and instead_of = @instead_of
)
