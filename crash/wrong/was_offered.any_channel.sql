-- wrong: takes the order of another channel
-- noticed by: quick steps:test_stock_17_an_answer
select exists (
  select from orders
   where shop = @shop and number = @instead_of and sku = @sku and verdict = 'not_enough'
)
