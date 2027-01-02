-- Takes all of the quantity or nothing. Returns one row: the verdict, and how many pieces are offered instead, if any.
-- No row means that nobody knows the item.
--
-- @shop text, @sku text, @quantity integer (1 or more)
--
-- Two who want the last piece meet at its row. The second waits, and then the database looks at the row again, at what the
-- first has left. So it decides and takes in one step.
--
-- It writes the row also when it refuses. So the number that it offers is the one that it decided on, and nobody can change
-- it before the refusal is committed: whoever comes next waits for this row. A number that is only read beside it would be
-- from the moment when the statement began, and that can be older than what the refusal has seen.
update stock
   set pieces = pieces - case when pieces >= @quantity then @quantity else 0 end
 where shop = @shop and sku = @sku
returning case when new.pieces < old.pieces then 'accepted' when old.pieces > 0 then 'not_enough' else 'sold_out' end,
          case when new.pieces = old.pieces then nullif(old.pieces, 0) end
