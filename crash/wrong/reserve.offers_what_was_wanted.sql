-- wrong: offers what was wanted
-- noticed by: quick
update stock
   set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when new.pieces < old.pieces then 'accepted' when old.pieces > 0 then 'not_enough' else 'sold_out' end,
          case when new.pieces = old.pieces and old.pieces > 0 then @quantity end
