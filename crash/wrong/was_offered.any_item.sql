-- wrong: takes an order for another item
-- noticed by: quick steps:test_stock_17_an_answer
select exists (
  select from orders
   where shop = @shop and feed = @feed and number = @instead_of and verdict = 'not_enough'
)
