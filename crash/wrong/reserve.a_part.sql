-- wrong: sells a part of what is wanted
-- noticed by: quick steps:test_stock_2_nobody storm
update stock
   set pieces = greatest(pieces - @quantity, 0)
 where shop = @shop and sku = @sku
returning case when old.pieces > 0 then 'accepted' else 'sold_out' end, null::integer
