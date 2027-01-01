-- wrong: offers one less than is there
-- noticed by: quick steps:test_stock_18_two storm
update stock
   set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when new.pieces < old.pieces then 'accepted' when old.pieces > 1 then 'not_enough' else 'sold_out' end,
          case when new.pieces = old.pieces and old.pieces > 1 then old.pieces - 1 end
