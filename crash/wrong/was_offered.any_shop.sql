-- wrong: takes the order of another shop
-- noticed by: quick
select exists (
  select from orders
   where feed = @feed and number = @instead_of and sku = @sku and verdict = 'not_enough'
)
