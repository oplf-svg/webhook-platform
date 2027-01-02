-- wrong: keeps the offered pieces for the buyer
-- noticed by: quick steps:test_stock_15_two storm
update stock
   set pieces = case when pieces >= @quantity then pieces - @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when old.pieces >= @quantity then 'accepted' when old.pieces > 0 then 'not_enough' else 'sold_out' end,
          case when old.pieces < @quantity then nullif(old.pieces, 0) end
