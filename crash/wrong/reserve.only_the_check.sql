-- wrong: leaves it to the check of the table
-- noticed by: quick steps:test_stock_1_many
update stock
   set pieces = pieces - @quantity
 where shop = @shop and sku = @sku
returning 'accepted', null::integer
