-- The runs of one repository as they stand here: number, attempt, status. For the program lost, which looks for each finished run
-- of GitHub's among them. Read as the role that may read only these columns of runs (and repository and seen).
select run_id, attempt, status
  from runs
 where repository = $1
