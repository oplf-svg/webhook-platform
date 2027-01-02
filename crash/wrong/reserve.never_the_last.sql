-- wrong: never sells the last piece
-- noticed by: quick steps:test_stock_1_many storm
update stock
   set pieces = pieces - case when pieces > @quantity then @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when new.pieces < old.pieces then 'accepted' when old.pieces > 1 then 'not_enough' else 'sold_out' end,
          case when new.pieces = old.pieces then nullif(old.pieces, 0) end
