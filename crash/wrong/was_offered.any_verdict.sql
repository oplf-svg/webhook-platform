-- wrong: takes an order that was never refused with an offer
-- noticed by: quick steps:test_stock_17_an_answer
select exists (
  select from orders
   where shop = @shop and feed = @feed and number = @instead_of and sku = @sku
)
