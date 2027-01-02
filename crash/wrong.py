"""Proves that the tests can fail: puts one mistake at a time into a copy, and looks whether the tests notice it.

Each mistake names the groups that have to notice it, every time. The storm notices more of them now and then, but a check
that depends on luck would prove nothing. Every one of these mistakes is easy to make. The unchanged copy has to pass first,
because otherwise a failure would prove nothing.

    python wrong.py           all of them
    python wrong.py 2/4       the second of four parts, which are about as long as each other (parts.py)
    python wrong.py NAME...   only these

The C# tests that noticed a mistake before (wrong_hints.txt) are run first. The whole suite is run before it may be said
that the C# tests do not notice it.
"""

import dataclasses
import hashlib
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import time

import parts
from world import ROOT, DynamoLocal, FirestoreEmulator, Postgres

HERE = pathlib.Path(__file__).resolve().parent
# SQL that does not even run would fail for a reason that proves nothing: syntax, or something that does not exist.
NOT_EVEN_SQL = re.compile(r"\b(42601|42703|42P01|42883|42P18|42804|42704|42P10)\b")
# These say that a test did not get as far as looking. Nobody gives up and nobody says yes only when nothing was asked: each
# try ends by itself after 12 seconds.
NOT_A_FINDING = re.compile(r"still not: (the database answers|every fault has happened|every stopped process|a commit waits for|somebody gave up|\w+ is ready)")
# A small storm is enough to notice one mistake.
STORM = {"STORM_EVENTS": "250", "STORM_TIMES": "1", "STORM_ATTEMPTS": "8", "STORM_LONGEST": "120", "STORM_SETTLED": "30"}


@dataclasses.dataclass(frozen=True)
class Wrong:
    """One mistake: what it is, the groups of tests that have to notice it, and where it goes."""

    name: str
    what: str
    noticed_by: tuple[str, ...]
    file: str
    changes: tuple[tuple[str, str], ...] = ()
    # Instead of changes: a whole file. The right statements can be written in many ways, so the wrong ones are complete.
    text: str = ""
    # For the group "steps": which of them.
    steps: str = ""

    def put_into(self, text):
        if self.text:
            return self.text
        for old, new in self.changes:
            if text.count(old) != 1:
                raise ValueError(f"{self.name}: stands {text.count(old)} times in {self.file}: {old}")
            text = text.replace(old, new)
        return text


def wrong_sql():
    for path in sorted((HERE / "wrong").glob("*.sql")):
        text = path.read_text(encoding="utf-8")
        what, by = re.match(r"-- wrong: (.+)\n-- noticed by: (.+)\n", text).groups()
        # "steps:test_9" names the one that has to notice it.
        groups = dict(group.partition(":")[::2] for group in by.split())
        statement = path.name.split(".")[0]
        yield Wrong(path.stem, f"`{statement}.sql` {what}", tuple(groups), f"db/{statement}.sql", text=text, steps=groups.get("steps", ""))


def wrong_code():
    quick, steps, storm = "quick", "steps", "storm"
    signature, envelope, feeds = "src/Platform.Core/Signature.cs", "src/Platform.Core/Envelope.cs", "src/Platform.Core/Feeds.cs"
    receiver, api, worker = "src/Platform.Api/Receiver.cs", "src/Platform.Api/Api.cs", "src/Platform.Data/EventWorker.cs"
    settings, database, ledger = "src/Platform.Data/WorkerSettings.cs", "src/Platform.Data/Database.cs", "src/Platform.Data/Ledger.cs"
    tokens, roles = "src/Platform.Data/EntraTokens.cs", "src/Platform.Data/Roles.cs"
    outage = "src/Platform.Data/Outage.cs"
    order, stock = "src/Platform.Core/Order.cs", "db/004_stock.sql"
    outbox = "db/005_outbox.sql"
    shops = "db/006_shops.sql"
    teller, courier, receivers = (f"src/Platform.Data/{name}.cs" for name in ("Teller", "Courier", "Receivers"))
    watch, program = "src/Platform.Data/TellingWatch.cs", "src/Platform.Worker/Program.cs"
    lost = "src/Platform.Data/Lost.cs"
    aws, dynamo, aws_settings, store = "src/Platform.Receiving/Receiver.cs", "src/Platform.Lambda/Dynamo.cs", "src/Platform.Lambda/Settings.cs", "src/Platform.Receiving/Store.cs"
    healer = "src/Platform.Healer/Healer.cs"
    healer_target, healer_records, healer_entry, healer_settings = (f"src/Platform.HealerAws/{name}.cs" for name in ("LambdaTarget", "DynamoRecords", "Entry", "Settings"))
    firestore, google_settings, google_server = "src/Platform.Google/Firestore.cs", "src/Platform.Google/Settings.cs", "src/Platform.Google/Server.cs"

    def change(name, what, noticed_by, file, *changes, steps=""):
        return Wrong(name, what, noticed_by, file, changes, steps=steps)

    mark = "        if (!await inbox.FinishAsync(claim, connection, transaction))\n            return (false, null);\n"
    after_mark, effect = '        Fault.At("worker.after_mark");\n', "        var verdict = await ledger.ApplyAsync(claim, order, connection, transaction);\n"
    # In Ledger, between taking the pieces and writing the order down.
    after_reserve = '        Fault.At("worker.after_reserve");\n'
    after_effect, commit = '        Fault.At("worker.after_effect");\n', "        await transaction.CommitAsync();\n"
    # What is to be told, written between the effect and the commit.
    tell = ('        // What is told is written together with what it tells: both happen, or neither.\n        if (verdict is not null)\n'
            '            await ledger.TellAsync(claim, (Order)order, verdict, connection, transaction);\n        Fault.At("worker.after_tell");\n')
    transaction = mark + after_mark + effect + after_effect + tell + commit
    again = "        await using var second = await connection.BeginTransactionAsync();\n"
    unreadable = "            await GiveBackAsync(claim, problem.Message, TimeSpan.Zero, forGood: true);\n"

    return [
        # What never got in.
        change("lost.any_attempt", "A run that was started again counts as stored by its first attempt", (quick,), lost, ("row.Attempt > run.Attempt ||", "row.Attempt > 0 ||")),
        change("lost.never_over", "A run counts as stored before its end is here", (quick,), lost, ('row.Status == "completed"', 'row.Status.Length > 0')),
        change("lost.refusal_is_no_run", "When GitHub refuses, nothing is missing", (quick,), lost, ("if (status < 500)", "if (status < 500 && status > 500)"),
               ('throw new Untold(status == 0 ? "GitHub did not answer." : $"GitHub did not answer, only an error ({status}).");', 'return "{\\"total_count\\":0,\\"workflow_runs\\":[]}"u8.ToArray();')),
        change("once.nothing_checked_holds", "A count that checked no run says that `once` holds", (quick,), "src/Platform.Data/Once.cs", ("Runs > 0 && ", "")),
        change("lost.empty_is_fine", "A list without any run is nothing to look for", (quick,), lost, ("if (found.Count == 0)", "if (found.Count < 0)")),
        change("lost.part_of_the_list", "A part of GitHub's list is taken for all of it", (quick,), lost, ('return found.Count >= total ? found : throw', 'return found.Count >= 0 ? found : throw')),
        change("lost.believes_the_count", "A count that stops at 1000 is taken for all the runs", (quick,), lost, ("if (total >= Most)\n", "if (total > Most)\n")),
        change("lost.first_page_only", "Only the first page is read", (quick,), lost, ("page <= Most / Page", "page <= 1")),
        change("lost.too_old", "A run is looked for however long ago it finished", (quick,), lost, ("run.Updated >= now - Window && ", "")),
        change("lost.too_fresh", "A run is looked for before its news can be here", (quick,), lost, ("run.Updated <= now - Fresh", "run.Updated <= now")),
        change("lost.accepts_every_attempt", "An accepted loss also covers later attempts", (quick,), lost, ("run.Attempt > allowed.GetValueOrDefault(run.Id)", "!allowed.ContainsKey(run.Id)")),

        # The healer of the arena.
        change("healer.at_the_first", "One bad answer is taken for an outage", (quick,), healer, ("public const int Enough = 3;", "public const int Enough = 1;")),
        change("healer.believes_at_once", "A new version counts as the one that works while the one before still answers", (quick,), healer, ("public const int Steady = 3;", "public const int Steady = 1;")),
        change("healer.needs_too_long", "A version is only known to work after ten looks, and an attack can be sooner", (quick,), healer, ("public const int Steady = 3;", "public const int Steady = 10;")),
        change("healer.counts_all_versions", "Right answers of one version are counted for the next", (quick,), healer, ("_right = version == _seen ? _right + 1 : 1;", "_right++;")),
        change("healer.not_in_a_row", "Right answers are counted across a bad one", (quick,), healer, ("        _right = 0;\n", "")),
        change("healer.follows_the_pointer", "The version that works is learned again and again, also from a slow cloud", (quick,), healer, ("            if (_works is null)\n", "")),
        change("healer.leaves_it_off", "A receiver that is switched off is taken for one with an unknown cause", (quick,), healer, ("CopiesAsync(cancel) >= copies", "CopiesAsync(cancel) >= 0")),
        change("healer.leaves_the_pointer", "The pointer stays on the broken version", (quick,), healer, ("await target.PointAsync(works, cancel);", "await target.PointAsync(await target.VersionAsync(cancel), cancel);")),
        change("healer.no_patience", "The next repair is tried before the last one can have worked", (quick,), healer, ("public const int Patience = 5;", "public const int Patience = 0;")),
        change("healer.no_patience_when_on", "A receiver that was switched on is given no time", (quick,), healer, ("            Say(Word.SwitchedOn, 1);\n            _wait = Patience;", "            Say(Word.SwitchedOn, 1);")),
        change("healer.one_hides_the_other", "When the copies cannot be looked at, the pointer is not either", (quick,), healer, ("        if (on)\n        {\n            Say(Word.SwitchedOn, 1);", "        if (!allowed)\n            return;\n        if (on)\n        {\n            Say(Word.SwitchedOn, 1);")),
        change("healer.guesses", "That no cause is known is said although one could not be looked at", (quick,), healer, ("allowed && pointed && !_puzzled", "!_puzzled")),
        change("healer.puzzled_for_ever", "That no cause is known is said at every look", (quick,), healer, ("            _puzzled = true;\n", "")),
        change("healer.waits_for_ever", "A call that hangs stops the healer", (quick,), healer, ("await call().WaitAsync(Longest, clock, cancel)", "await call()")),
        change("healer.trouble_each_time", "The same trouble is said again at every look", (quick,), healer, ("        else if (_trouble.Add(what))\n", "        else if (_trouble.Add(what) || true)\n")),
        change("healer.does_not_look", "It waits until the time is over and never looks", (quick,), healer, ("            await LookAsync(cancel);\n", "")),
        change("healer.only_what_is_there", "A record that is gone is not missed", (quick,), healer, ("_known.Where(one => now!.GetValueOrDefault(one.Key) != one.Value)", "_known.Where(one => now!.TryGetValue(one.Key, out var record) && record != one.Value)")),
        change("healer.damage_each_time", "The same damage is said again at every look", (quick,), healer, ("damaged.Count(one => _damaged.Add(one.Key)) is", "damaged.Count(one => _damaged.Add(one.Key) || true) is")),
        change("healer.one_stops_the_rest", "One record that cannot be written keeps the others waiting", (quick,), healer, ("                continue;\n            _damaged", "                return;\n            _damaged")),
        change("healer.copies_the_damage", "A changed record is taken over into the second copy", (quick,), healer, ("        var damaged = _known", "        foreach (var (key, record) in now!.Where(one => _known.ContainsKey(one.Key)))\n            _known[key] = record;\n        var damaged = _known")),
        change("healer.forgets_the_copy", "A healer that is started again begins with an empty copy", (quick,), healer, ("_known = new(rows!, StringComparer.Ordinal);", "_known = new(StringComparer.Ordinal);")),
        change("healer.copied_before_it_is", "A record counts as copied although the copy failed", (quick,), healer, ("            if (await WriteAsync(copy, key, record, cancel))\n", "            if (await WriteAsync(copy, key, record, cancel) || true)\n")),

        # The same on AWS.
        change("healer_aws.any_answer", "Any answer with 200 counts as the receiver's", (quick,), healer_target, ("read.RootElement.TryGetProperty(\"runs\", out var runs) && runs.ValueKind == JsonValueKind.Array", "read.RootElement.TryGetProperty(\"runs\", out _)")),
        change("healer_aws.refused_is_wrong", "That it may not run looks like any other bad answer", (quick,), healer_target, ("return Look.Refused;", "return Look.Wrong;")),
        change("healer_aws.no_number_is_off", "A function without a number of its own is taken for one that is switched off", (quick,), healer_target, ("?? int.MaxValue", "?? 0")),
        change("healer_aws.silence_stops_it", "No answer at all ends the healer", (quick,), healer_target, ("problem is HttpRequestException or JsonException", "problem is JsonException")),
        change("healer_aws.reads_what_was", "It reads the records as they were a moment ago", (quick,), healer_records, ("ConsistentRead = true", "ConsistentRead = false")),
        change("healer_aws.first_page_only", "Records after the first page count as gone", (quick,), healer_records, ("while (from is { Count: > 0 });", "while (false);")),
        change("healer_aws.any_order", "The same record with its fields in another order looks changed", (quick,), healer_records, ("item.OrderBy(field => field.Key, StringComparer.Ordinal)", "item")),
        change("healer_aws.odd_field_is_nothing", "A field of an unknown kind is passed over, and lost when the record is written back", (quick,), healer_records, ("_ => new JsonObject { [Unknown] = true },", "_ => new JsonObject { [\"NULL\"] = true },")),
        change("healer_aws.takes_a_hint", "It can be told what was done", (quick,), healer_entry, ("json.RootElement.EnumerateObject().ToList() is [{ Name: \"round\", Value.ValueKind: JsonValueKind.String } only]", "json.RootElement.EnumerateObject().ToList() is [{ Name: \"round\", Value.ValueKind: JsonValueKind.String } only, ..]")),
        change("healer_aws.log_stops_it", "A moment that cannot be written ends the log", (quick,), healer_entry, ("            catch (Exception problem)\n", "            catch (Exception problem) when (problem is AmazonDynamoDBException)\n")),
        change("healer_aws.counts_what_is_lost", "A moment that was not written is counted as written", (quick,), healer_entry, ("return (number, written);", "return (number, number);")),
        change("healer_aws.too_slow", "The healer gives up while its repair is still on the way", (quick,), healer_entry, ("OneCall = TimeSpan.FromSeconds(2)", "OneCall = TimeSpan.FromSeconds(3)")),
        change("healer_aws.writes_over", "A moment can be written over", (quick,), healer_entry, ("                    ConditionExpression = \"attribute_not_exists(pk)\",\n", "")),
        change("healer_aws.any_function", "It can be pointed at the receiver of the site", (quick,), healer_settings, ("^arena-[a-z0-9-]{1,50}", "^[a-z0-9-]{1,50}")),
        change("healer_aws.any_address", "It can be told to ask somebody else", (quick,), healer_settings, ("on\\.aws\\z", "on\\.aws")),
        change("healer_aws.one_table_for_two", "The records and their second copy can be the same table", (quick,), healer_settings, ("names.Distinct(StringComparer.Ordinal).Count() != names.Length", "names.Length == 0")),

        # Who is let in.
        change("signature.every_one", "Every signature is right", (quick, storm), signature, ("var right = false;", "var right = true;")),
        change("signature.only_the_start", "Only the first bytes of a signature are compared", (quick,), signature,
               ("FixedTimeEquals(wanted, signature)", "FixedTimeEquals(wanted.AsSpan(0, 8), signature.AsSpan(0, 8))")),
        change("signature.any_length", "A cut signature is compared as far as it goes", (quick, storm), signature,
               ("CryptographicOperations.FixedTimeEquals(wanted, signature)", "wanted.AsSpan().StartsWith(signature)"),
               ("                && length == signature.Length)\n                offered.Add(signature);", ")\n                offered.Add(signature[..length]);")),
        change("signature.any_kind", "A signature of another kind counts as ours", (quick, storm), signature,
               ("part.StartsWith(Version, StringComparison.Ordinal)", "part.Contains(',', StringComparison.Ordinal)"), ("part[Version.Length..]", "part[(part.IndexOf(',', StringComparison.Ordinal) + 1)..]")),
        change("signature.ordinary_comparison", "A signature is compared byte by byte, and how long that takes tells how much was right", (quick,), signature,
               ("CryptographicOperations.FixedTimeEquals(wanted, signature)", "wanted.AsSpan().SequenceEqual(signature)")),
        change("time.any", "The time is not checked", (quick, storm), envelope, ("Math.Abs(distance) <= (long)Limits.Clock.TotalSeconds", "Math.Abs(distance) >= 0 * (long)Limits.Clock.TotalSeconds")),
        change("time.any_in_the_future", "A time in the future is fine", (quick, storm), envelope, ("Math.Abs(distance)", "distance")),
        change("time.an_hour", "A recorded request is good for an hour", (quick, storm), "src/Platform.Core/Limits.cs", ("FromMinutes(5)", "FromHours(1)")),
        change("time.before_the_body", "The time is only checked before the body has come", (quick,), receiver,
               ("        // Once more, because a body can take its time.\n        if (!envelope.IsCurrent(clock.GetUtcNow()))", "        if (body.Length < 0)")),
        change("id.with_a_dot", "An id may have a dot, so signed bytes can be cut in two ways", (quick, storm), envelope, ("c is '_' or ':' or '-'", "c is '_' or ':' or '-' or '.'")),
        change("header.first_of_several", "Of a header that is there twice, the first one counts", (quick,), envelope, ("id is not [{ } theId]", "id is not [{ } theId, ..]")),
        change("feeds.any_secret", "A feed can sign for another feed", (quick, storm), feeds,
               ("=> _feeds.GetValueOrDefault(name, _nobody);", "=> _feeds.TryGetValue(name, out var feed) ? feed with { Secrets = [.. _feeds.Values.SelectMany(one => one.Secrets)] } : _nobody;")),
        change("feeds.the_first_for_nobody", "A feed that does not exist is taken for another one", (quick, storm), feeds, ("_feeds.GetValueOrDefault(name, _nobody)", "_feeds.GetValueOrDefault(name, _feeds.Values[0] with { Shop = _nobody.Shop })")),
        change("feeds.nobody_has_a_known_secret", "The secrets that nobody should know are always the same", (quick,), feeds, ("RandomNumberGenerator.GetBytes(32)", "new byte[RandomNumberGenerator.GetInt32(32, 33)]")),
        change("feeds.fewer_secrets", "How long an answer takes tells how many secrets a feed has", (quick,), feeds, ("SecretsOfEach - secrets.Count", "Math.Min(0, SecretsOfEach - secrets.Count) + (secrets.Count == 0 ? 1 : 0)")),
        change("feeds.zeros_make_another_secret", "A secret with a zero at its end counts as another one", (quick,), feeds, (".TrimEnd((byte)0)", ".TrimEnd((byte)0) is var _ ? secret : secret")),
        change("feeds.shared_secret", "Two feeds may have the same secret", (quick,), feeds, ("secrets.Distinct().Count() != secrets.Count", "secrets.Distinct().Count() > secrets.Count")),
        change("receive.tells_who_exists", "The answer tells which feeds exist", (quick, storm), receiver,
               ("        if (!Signature.IsRight(", "        if (known.Shop.Length == 0)\n            return Answer(StatusCodes.Status404NotFound, \"unknown\");\n        if (!Signature.IsRight(")),
        change("receive.too_much", "A body may be four times as large", (quick, storm), "src/Platform.Core/Limits.cs", ("256 * 1024", "1024 * 1024")),
        change("receive.only_its_length", "Without a length, a body can have any size", (quick,), api, ("server.Limits.MaxRequestBodySize = Limits.BodyBytes;", "server.Limits.MaxRequestBodySize = null;")),
        change("receive.keeps_quiet_about_closing", "After a body that is too large the connection ends, and the answer does not say so", (quick, steps), receiver,
               ('request.HttpContext.Response.Headers.Connection = "close";', "_ = request;"), steps="test_github_3"),
        # What is kept.
        change("refuse.in_silence", "Nobody hears that a feed is refused", (quick, steps), "src/Platform.Api/Refusals.cs",
               ("            Refused(_log, feed, number, reason);", "            _ = (_log, feed, number, reason);"), steps="test_1_forged"),
        change("refuse.forgets_the_rest", "The last refusals are never said", (quick,), "src/Platform.Api/Refusals.cs", ("            Say(feed, reason, count);\n    }\n\n    void Say", "            _ = (feed, reason, count);\n    }\n\n    void Say")),
        change("refuse.a_line_for_each", "Anybody can fill the log", (quick, steps), "src/Platform.Api/Refusals.cs", ("clock.GetElapsedTime(last) < Pause", "clock.GetElapsedTime(last) < -Pause"), steps="test_1_forged"),
        change("receive.stores_first", "Everything is stored, and only then checked", (quick, storm), receiver,
               ("        if (!Signature.IsRight(", "        await inbox.StoreAsync(feed, envelope.Id, known.Shop, body);\n        if (!Signature.IsRight(")),
        change("receive.yes_before_it_is_stored", "It says yes before the database does", (quick, storm), receiver,
               ("stored = await inbox.StoreAsync(known.Name, id, known.Shop, body);", "stored = Stored.New;\n            _ = inbox.StoreAsync(known.Name, id, known.Shop, body);\n            await Task.Yield();")),
        change("receive.yes_without_a_database", "Without the database it still says yes", (quick, storm), receiver,
               ('Answer(StatusCodes.Status503ServiceUnavailable, "not stored")', 'Answer(StatusCodes.Status202Accepted, "stored")')),
        change("receive.as_text", "The body is read as text", (quick, storm), receiver, ("return (buffer.ToArray(), 0);", "return (System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(buffer.ToArray())), 0);")),
        change("receive.logs_the_body", "The body is written into the log", (steps, storm), receiver,
               ("        Took(log, stored ==", "        var said = id + System.Text.Encoding.UTF8.GetString(body);\n        Took(log, stored =="), ("known.Name, id, stored);", "known.Name, said, stored);"), steps="nothing_wrong"),
        change("database.cancels_a_commit", "A commit that waits for the standby is cancelled, and that is taken for a yes", (steps,), database, ("CancellationTimeout = -1;", "CancellationTimeout = 2000;"), steps="test_16"),
        change("database.waits_for_ever", "A database that hangs is waited for", (steps,), database, ("CommandTimeout = 8;", "CommandTimeout = 0;"), steps="test_11_the_database_hangs_on_an_open_connection"),
        change("database.yes_before_the_disk", "The database says yes before it is on the disk", (steps,), database, ("-c statement_timeout=5s", "-c synchronous_commit=off -c statement_timeout=5s"), steps="test_11"),
        # What is done with it.
        change("work.effect_before_the_mark", "The effect is made first, and marked in a second transaction", (steps, storm), worker,
               (transaction, effect + tell + commit + after_effect + again + mark.replace("transaction)", "second)") + after_mark + commit.replace("transaction", "second")), steps="test_7"),
        change("work.mark_before_the_effect", "It is marked first, and the effect is made in a second transaction", (steps, storm), worker,
               (transaction, mark + commit + after_mark + again + effect.replace("transaction)", "second)") + after_effect + tell.replace("transaction)", "second)") + commit.replace("transaction", "second")), steps="test_7"),
        change("work.ignores_the_loss", "A worker goes on although it lost its claim", (steps,), worker, (mark, "        await inbox.FinishAsync(claim, connection, transaction);\n"), steps="test_8"),
        change("work.never_commits", "Nothing is ever committed", (quick,), worker, (commit, "        await transaction.RollbackAsync();\n")),
        change("work.gives_up_at_once", "A step that fails once is not tried again", (quick,), worker, ("settings.DelayAfter(claim.Attempt), forGood: false)", "settings.DelayAfter(claim.Attempt), forGood: true)")),
        change("work.trouble_counts", "Trouble with the database counts against the event", (quick, steps), worker, ("forGood: false, counts: false", "forGood: false, counts: true"), steps="test_14"),
        change("work.all_loops_are_careless", "Every loop takes what may have killed its worker", (steps,), worker, ("(number == 0), stop)", "(number >= 0), stop)"), steps="test_12"),
        change("work.no_loop_is_careful", "No loop takes what a dead worker had", (steps, storm), worker, ("(number == 0), stop)", "(number < 0), stop)"), steps="test_7"),
        change("work.aside_in_silence", "Nobody hears what is set aside", (steps,), worker, ("                SetAside(log, aside.Feed, aside.EventId, aside.Attempts, aside.Reason);", "                _ = aside;"), steps="test_12"),
        change("work.everything_is_trouble", "A mistake is waited out as if it was an outage", (quick, steps), "src/Platform.Data/Trouble.cs",
               ('code[..2] is "08" or "53" or "57" or "58" || code is "40001" or "40P01" or "55P03" or "55006"', "code.Length > 0"), steps="test_17"),
        change("work.nothing_is_trouble", "An outage ends the worker and counts against its events", (quick, steps), "src/Platform.Data/Trouble.cs",
               ('code[..2] is "08" or "53" or "57" or "58" || code is "40001" or "40P01" or "55P03" or "55006"', "code.Length == 0"), steps="test_11"),
        change("work.asks_as_often_while_away", "A database that is away is asked as often as ever", (quick,), worker, ("DelayWhileAway(++failed)", "DelayWhileAway(Math.Min(++failed, 1))")),
        change("work.waits_without_limit", "The waits for a database that is away grow without limit", (quick,), settings, ("Math.Min(longest, Pause.Ticks", "Math.Max(longest, Pause.Ticks")),
        change("work.never_starts_over", "After the database is back, the next trouble waits as long as the last", (quick,), worker, ("                    failed = 0;\n", "")),
        change("work.away_at_every_try", "That the database is away is said at every try", (quick,), outage, ("clock.GetElapsedTime(_last) < Again", "clock.GetElapsedTime(_last) < TimeSpan.Zero")),
        change("work.a_late_try_says_away", "A try from before the database came back says it is away again", (quick,), outage, ("if (first && before != _over)", "if (first && before > _over)")),
        change("work.away_is_said_only_once", "A database that stays away is said once and never again", (quick,), outage, ("clock.GetElapsedTime(_last) < Again", "clock.GetElapsedTime(_last) < TimeSpan.MaxValue")),
        change("work.new_cause_waits", "A new kind of trouble waits its turn like the old one", (quick,), outage, ('!_said.Add(cause)', '!_said.Add("any")')),
        change("work.causes_take_turns", "Two causes that take turns are said at every turn", (quick,), outage, ("_last = clock.GetTimestamp();", "_last = clock.GetTimestamp();\n            _said.IntersectWith([cause]);")),
        change("work.one_loop_says_all_is_well", "A loop that gets through says it is over while another still fails", (quick,), outage, ("if (!_failing.Remove(loop) || _failing.Count > 0)", "if (!_failing.Remove(loop) && _said.Count == 0)")),
        change("work.trouble_without_its_cause", "The line about trouble comes without the exception", (quick,), outage, ("Trouble(log, problem, cause", "Trouble(log, null!, cause")),
        change("work.trouble_said_quietly", "Trouble with the database is only a warning", (quick,), outage, ('LogLevel.Error, "trouble with', 'LogLevel.Warning, "trouble with')),
        change("work.counts_from_the_start", "The tries of earlier lines are counted again", (quick,), outage, ("_last = clock.GetTimestamp();\n            _tries = 0;", "_last = clock.GetTimestamp();")),
        change("work.away_asks_more_than_idle", "With a long pause, a database that is away is asked more often than an empty queue", (quick,), settings, ("Pause.Ticks * 2, TroubleDelay", "Pause.Ticks, TroubleDelay")),
        change("work.waits_through_a_stop", "Asked to stop, it sits out its wait", (quick,), worker, ("Task.Delay(wait, _clock, stop.Token)", "Task.Delay(wait, _clock, CancellationToken.None)")),
        change("work.drops_the_unreadable", "What cannot be understood is marked as done", (quick, steps, storm), worker,
               (unreadable, "            await using var connection = await source.OpenConnectionAsync();\n            await using var transaction = await connection.BeginTransactionAsync();\n"
                            "            await inbox.FinishAsync(claim, connection, transaction);\n            await transaction.CommitAsync();\n            Failed(log, claim.Feed, claim.EventId, claim.Attempt, problem);\n"), steps="test_13"),
        change("work.tries_the_unreadable_again", "What cannot be understood is tried again and again", (quick, steps), worker, (unreadable, unreadable.replace("true", "false")), steps="test_13"),
        change("work.tries_the_known_order_again", "An order that is already there is tried again and again", (quick,), worker,
               ('"the order is already there", TimeSpan.Zero, forGood: true', '"the order is already there", TimeSpan.Zero, forGood: false')),
        change("work.does_not_stop", "Asked to stop, it takes the next event", (steps,), worker, ("while (!stop.IsCancellationRequested)", "while (settings.Loops > 0)"), steps="test_15"),
        change("work.goes_on_with_less", "When one of its loops breaks, a worker goes on with the others", (steps,), worker, ("await stop.CancelAsync();", "await Task.Yield();"), steps="says_so"),
        change("work.stuck_never_waits_longer", "An event that meets trouble again and again comes back as soon as ever", (quick,), settings, ("Math.Clamp(tries, 1, 4) - 1", "0")),
        change("work.stuck_is_forgotten", "How often an event met trouble does not reach its wait", (quick,), worker, ("_stuck.Again(claim.Feed, claim.EventId, troubled)", "1")),
        change("work.stuck_said_each_time", "A stuck event is said again at every try", (quick,), "src/Platform.Data/Stuck.cs", ("tries == SaidAt", "tries >= SaidAt")),
        change("work.slow_is_the_events_fault", "A transaction that was only slow counts against the event", (quick,), "src/Platform.Data/Trouble.cs", ('code == "25P04" || ', "")),
        change("work.stall_is_the_events_fault", "A transaction that the database ended as idle counts against the event", (quick,), "src/Platform.Data/Trouble.cs", ('code == "25P03" || ', "")),
        change("work.success_forgets_nothing", "Only more trouble looks at what was counted, so success never forgets", (quick,), worker,
               ("        var troubled = _stuck.Take(claim.Feed, claim.EventId);\n", ""), ("claim.EventId, troubled)", "claim.EventId, _stuck.Take(claim.Feed, claim.EventId))")),
        change("work.remembers_what_is_gone", "An event that is no longer ours stays remembered", (quick,), worker, ("        if (state is null)\n            _stuck.Take(claim.Feed, claim.EventId);\n", "")),
        change("work.remembers_without_end", "What is left over piles up for ever", (quick,), "src/Platform.Data/Stuck.cs", ("_tries.Count >= Most", "_tries.Count < 0")),
        change("work.same_moment", "Events that met trouble come back together", (quick,), settings, ("TroubleDelay * (1 + Chance())", "TroubleDelay * (2 - Random.Shared.Next(1))")),
        change("work.same_wait", "Each wait is as short as the first", (quick,), settings, ("Math.Pow(2, Math.Clamp(attempt, 1, 12) - 1)", "Math.Pow(1, Math.Clamp(attempt, 1, 12) - 1)")),
        # Who gets the last piece, and who is offered what is left.
        change("stock.taken_apart", "The pieces are taken for good before the order is written", (quick,), ledger,
               (after_reserve, '        await using (var apart = new NpgsqlCommand("commit; begin", connection, transaction))\n            await apart.ExecuteNonQueryAsync();\n' + after_reserve)),
        change("stock.given_back_twice", "What was taken back with the transaction is given back once more", (quick,), worker,
               ('        await GiveBackAsync(claim, $"a step failed', '        await using var back = source.CreateCommand($"update stock set pieces = pieces + {Order.Read(claim.Body).Quantity}");\n            await back.ExecuteNonQueryAsync();\n'
                '        await GiveBackAsync(claim, $"a step failed')),
        change("stock.unknown_is_sold_out", "An item that nobody knows is sold out", (quick, steps, storm), ledger,
               ('throw new UndecidableException("nobody knows the item")', "new Verdict(Verdict.SoldOut, null)"), steps="test_stock_5_an_item"),
        change("stock.unknown_is_tried_again", "An order that nobody can decide is tried again and again", (quick, steps), worker,
               ("problem is UnreadableException or UndecidableException", "problem is UnreadableException"), steps="test_stock_5_an_item"),
        change("stock.refused_is_tried_again", "A refusal is taken for a failure and tried again", (quick, steps, storm), ledger,
               (after_reserve, after_reserve + '        if (verdict.Says != Verdict.Accepted)\n            throw new InvalidOperationException("refused");\n'), steps="test_stock_1_many"),
        change("stock.refused_is_set_aside", "A refused order is set aside for a person", (quick, steps, storm), ledger,
               (after_reserve, after_reserve + '        if (verdict.Says != Verdict.Accepted)\n            throw new UndecidableException("refused");\n'), steps="test_stock_1_many"),
        change("stock.holding_is_a_mistake", "Waiting for an item that somebody holds counts against the event", (quick, steps), "src/Platform.Data/Trouble.cs",
               (' or "55P03" or "55006"', ' or "55006"'), steps="test_stock_9_a_worker"),
        change("answer.not_looked_up", "An answer may name any order", (quick, steps, storm), ledger,
               ("order.InsteadOf is not null && !await", "order.InsteadOf is null && order.Quantity == 0 && !await"), steps="test_stock_17_an_answer"),
        change("answer.not_read", "What an order answers is not read", (quick, steps, storm), order,
               ('root.TryGetProperty("instead_of", out _) ? Code(root, "instead_of") : null', 'root.TryGetProperty("instead_of", out _) ? null : (string?)null'), steps="test_stock_17_an_answer"),
        change("answer.any_text", "An answer may name anything", (quick,), order, ('? Code(root, "instead_of") : null', '? Text(root, "instead_of") : null')),
        change("answer.wrong_is_none", "An answer that names no order counts as none", (quick,), order,
               ('root.TryGetProperty("instead_of", out _) ?', 'root.TryGetProperty("instead_of", out var answered) && answered.ValueKind == JsonValueKind.String ?')),
        # One process for both (PLATFORM_WORKER=inside).
        change("one.no_worker", "With PLATFORM_WORKER=inside the API takes events, and nothing makes their effect", (quick, steps), api,
               ("builder.Services.AddHostedService(services => new EventWorker(pool, work, new Ledger(receivers), settings, services.GetRequiredService<ILogger<EventWorker>>(),\n                teller: Teller.For(receivers, pool, settings, services.GetRequiredService<ILogger<Teller>>()),\n                watch: new TellingWatch(pool, receivers, settings, services.GetRequiredService<ILogger<TellingWatch>>())));", "_ = (pool, settings);"),
               steps="test_7_one"),
        change("one.any_word", "Another word than \"inside\" also puts the worker into the API", (quick,), api, ('"inside" => true,', '"inside" or "yes" => true,')),
        change("one.stop_together", "Asked to stop, the server and the worker end at the same moment, so an event taken at the end may wait", (quick,), api,
               ("options => options.ShutdownTimeout = StopTime);", "options => (options.ShutdownTimeout, options.ServicesStopConcurrently) = (StopTime, true));")),
        change("one.short_stop", "The API with its worker has 5 seconds to stop", (quick,), api, ("TimeSpan.FromSeconds(25);", "TimeSpan.FromSeconds(5);")),
        change("one.broken_is_fine", "An API whose worker broke ends with 0", (quick,), api, ("IsCompletedSuccessfully: true } ? 1 : 0;", "IsCompletedSuccessfully: true } ? 0 : 0;")),
        change("one.same_name", "The worker's pool has the API's name, and nobody can tell them apart", (quick,), api,
               (': builder.Configuration[name], "worker");', ': builder.Configuration[name], "api");')),
        change("receive.any_slow_body", "A body may trickle in as slowly as it likes", (quick,), api,
               ("new MinDataRate(bytesPerSecond: 4096,", "new MinDataRate(bytesPerSecond: 1,")),
        change("database.never_lets_go", "A stopped worker holds its rows for ever", (steps,), database, (" -c idle_in_transaction_session_timeout=5s -c transaction_timeout=10s", ""), steps="test_9"),
        change("effect.forgets_the_sum", "The total is only the last amount", (quick, storm), "db/effect.sql", ("total.cents + excluded.cents", "excluded.cents")),
        change("effect.no_safety_net", "There is no safety net", (quick,), "db/002_orders.sql", ("constraint orders_once unique (shop, feed, number)", "constraint orders_once check (shop <> number)")),
        change("effect.one_net_for_all_shops", "Two shops cannot use the same number", (quick,), "db/002_orders.sql", ("unique (shop, feed, number)", "unique (number)")),
        change("effect.one_net_for_all_channels", "Two channels of a shop cannot use the same number", (quick, steps), "db/002_orders.sql", ("unique (shop, feed, number)", "unique (shop, number)"), steps="test_18"),
        change("effect.a_net_for_each_event", "An order counts again when it comes with another id", (quick, steps), "db/002_orders.sql", ("unique (shop, feed, number)", "unique (shop, feed, number, event_id)"), steps="test_18"),
        change("effect.shop_from_the_text", "The event says whose it is", (quick,), ledger,
               ('Text(command, "shop", claim.Shop);\n        Text(command, "feed", claim.Feed);\n        Text(command, "event_id"',
                 'Text(command, "shop", System.Text.Json.JsonDocument.Parse(claim.Body).RootElement.TryGetProperty("shop", out var shop) ? shop.GetString()! : claim.Shop);\n        Text(command, "feed", claim.Feed);\n        Text(command, "event_id"')),
        change("order.twice_the_same_name", "Of a name that stands twice, the last one counts", (quick,), "src/Platform.Core/Order.cs", ("AllowDuplicateProperties = false", "AllowDuplicateProperties = true")),
        change("order.another_end", "Something comes out of reading that is neither an order nor unreadable", (quick,), "src/Platform.Core/Order.cs", ("problem is JsonException or InvalidOperationException", "problem is JsonException")),
        change("order.repeats_what_it_got", "A reason repeats what stood in the event", (quick,), "src/Platform.Core/Order.cs", ('throw new UnreadableException("not a type that is known")', 'throw new UnreadableException("not a type that is known: " + Text(root, "type"))')),
        # Signing in to the database.
        change("sign_in.password_by_default", "Without the setting, the program signs in with a password", (quick,), database,
               ('switch (setting("PLATFORM_DATABASE_SIGN_IN"))', 'switch (setting("PLATFORM_DATABASE_SIGN_IN") ?? "password")')),
        change("sign_in.password_where_there_is_an_identity", "Where Container Apps gives an identity, a password still works", (quick,), database,
               ('''                if (!string.IsNullOrEmpty(setting("IDENTITY_ENDPOINT")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IDENTITY_ENDPOINT"))
                    || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CONTAINER_APP_NAME")))
                    throw new InvalidOperationException("PLATFORM_DATABASE_SIGN_IN is \\"password\\", but this program has an identity: here it signs in with that.");
''', "")),
        change("sign_in.password_in_azure", "A server in Azure is signed in to with a password", (quick,), database,
               ("if (Server.Azure.MayHaveToken(new NpgsqlConnectionStringBuilder(connection).Host ?? \"\"))", "if (connection.Length == 0)")),
        change("sign_in.any_server", "The token goes to whatever server the connection string names", (quick,), database,
               ("host.Contains(',', StringComparison.Ordinal) || !server.MayHaveToken(host)", "host.Length == 0")),
        change("sign_in.own_root", "A root certificate of anybody's may vouch for the server", (quick,), database,
               ("if (!string.IsNullOrEmpty(settings.RootCertificate) && !server.OwnRoot)", "if (!string.IsNullOrEmpty(settings.RootCertificate) && settings.RootCertificate.Length == 0)")),
        change("token.follows_redirects", "The identity's header follows wherever the platform's answer points", (quick,), tokens,
               ("AllowAutoRedirect = false", "AllowAutoRedirect = true")),
        change("sign_in.less_than_verify_full", "The token may go to a server whose name was not checked", (quick,), database,
               ("if (settings.SslMode != SslMode.VerifyFull)", "if (settings.SslMode < SslMode.Require)")),
        change("sign_in.any_address_for_tokens", "The identity's header may go to any address", (quick,), database,
               ("\n        && (uri.Host == \"localhost\" || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address))", "")),
        change("sign_in.one_token_for_all", "One token serves every connection, also after it ran out", (quick,), database,
               ("builder.UsePasswordProvider(_ => throw new NotSupportedException(\"This program opens connections only asynchronously.\"), (_, cancel) => tokens.GetAsync(cancel));",
                "builder.UsePeriodicPasswordProvider((_, cancel) => tokens.GetAsync(cancel), TimeSpan.FromDays(1), TimeSpan.FromSeconds(5));")),
        change("token.any_text", "Whatever the answer holds is sent as the password", (quick,), tokens, ("return token.Length is > 0 and <= 16 * 1024 && token.Split", "return token.Length > 0 || token.Split")),
        change("token.repeats_the_answer", "The message repeats the platform's answer, which may hold a token", (quick,), tokens,
               ('but {(int)response.StatusCode}", null)', 'but {(int)response.StatusCode}: {System.Text.Encoding.UTF8.GetString(body)}", null)')),
        change("token.no_trouble", "Without a token the program breaks instead of trying again", (quick,), tokens, (": NpgsqlException(message, inner);", ": Exception(message, inner);")),
        change("token.another_header", "The header that proves the program may has the name that other platforms use", (quick,), tokens, ('TryAddWithoutValidation("X-IDENTITY-HEADER", header)', 'TryAddWithoutValidation("Metadata", header)')),
        # The stock's table.
        change("stock.no_last_defence", "The table lets in less than nothing", (quick,), stock, (" constraint never_less_than_nothing check (pieces >= 0)", "")),
        change("stock.any_offer", "The table takes an offer of nothing, and of what was wanted", (quick,), stock, ("offered between 1 and quantity - 1", "offered between 0 and quantity")),
        change("stock.offer_for_anybody", "The table takes an offer in any order, and a refusal without one", (quick,), stock, ("(verdict = 'not_enough') = (offered is not null) and ", "")),
        change("stock.any_verdict", "The table takes any verdict", (quick,), stock, (" constraint a_known_verdict check (verdict in ('accepted', 'not_enough', 'sold_out'))", "")),
        # The table of the tellings.
        change("outbox.any_state", "The table takes any state of a telling", (quick,), outbox, (" constraint a_known_state_of_a_telling check (state in ('waiting', 'told', 'aside'))", "")),
        change("outbox.any_length", "The table takes a telling of any length, also an empty one", (quick,), outbox, (" constraint a_short_telling check (octet_length(body) between 1 and 2048)", "")),
        change("outbox.fewer_than_no_try", "The table takes a count of tries below nothing", (quick,), outbox, (" constraint never_less_than_no_try check (attempts >= 0)", "")),
        change("outbox.held_when_done", "The table lets a sender hold what is told or set aside", (quick,), outbox, ("  constraint a_token_only_while_it_waits check (token is null or state = 'waiting'),\n", "")),
        change("outbox.aside_in_silence", "The table takes a telling set aside without a reason", (quick,), outbox, ("  constraint a_telling_set_aside_has_a_reason check (state <> 'aside' or reason is not null),\n", "")),
        change("outbox.told_without_a_moment", "The table takes a telling that is told and does not say when", (quick,), outbox, ("  constraint told_has_its_moment check ((state = 'told') = (told_at is not null)),\n", "")),
        change("outbox.aside_without_a_moment", "The table takes a telling set aside that does not say when", (quick,), outbox, (",\n  constraint set_aside_has_its_moment check ((state = 'aside') = (aside_at is not null))", "")),
        # The shops, each in its own rows.
        change("shops.orders_open", "The table of the orders shows every shop to whoever named one", (quick,), shops, ("alter table orders enable row level security;\n", "")),
        change("shops.totals_open", "The table of the totals shows every shop to whoever named one", (quick,), shops, ("alter table totals enable row level security;\n", "")),
        change("shops.stock_open", "The table of the stock shows every shop to whoever named one", (quick,), shops, ("alter table stock enable row level security;\n", "")),
        change("shops.outbox_open", "The table of the tellings shows every shop to whoever named one", (quick,), shops, ("alter table outbox enable row level security;\n", "")),
        change("shops.owner_passes", "The owner of the stock's table is not held", (quick,), shops, ("alter table stock force row level security;\n", "")),
        change("shops.every_shop", "The rule of the orders lets every shop through", (quick,), shops, ("on orders\n  using (coalesce(current_setting('platform.shop', true), '') in ('', shop))", "on orders\n  using (true)")),
        change("shops.writes_for_another", "A named shop can write a total for another shop", (quick,), shops, ("on totals\n  using (coalesce(current_setting('platform.shop', true), '') in ('', shop))", "on totals\n  using (coalesce(current_setting('platform.shop', true), '') in ('', shop)) with check (true)")),
        change("shops.none_named_sees_nothing", "Without a named shop there is no stock, which an older program never names", (quick,), shops, ("on stock\n  using (coalesce(current_setting('platform.shop', true), '') in ('', shop))", "on stock\n  using (current_setting('platform.shop', true) = shop)")),
        change("shops.empty_is_a_name", "What a transaction leaves behind on its connection counts as a shop of no name", (quick,), shops, ("on outbox\n  using (coalesce(current_setting('platform.shop', true), '') in ('', shop))", "on outbox\n  using (current_setting('platform.shop', true) is null or current_setting('platform.shop', true) = shop)")),
        # Telling. See docs/contract-telling.md.
        change("teller.after_the_commit", "What is to be told is written after the verdict is committed, and a worker that dies between the two tells nothing", (steps,), worker,
               ('        if (verdict is not null)\n            await ledger.TellAsync(claim, (Order)order, verdict, connection, transaction);\n', ""),
               ('        Fault.At("worker.after_commit");\n', '        Fault.At("worker.after_commit");\n        if (verdict is not null)\n            await ledger.TellAsync(claim, (Order)order, verdict, connection, null!);\n'), steps="test_telling_6"),
        change("teller.only_the_accepted", "Who was refused is not told", (quick,), worker, ("        if (verdict is not null)\n            await ledger.TellAsync(", "        if (verdict is { Says: Verdict.Accepted })\n            await ledger.TellAsync(")),
        change("teller.unnamed_in_silence", "A feed that no receiver is named for is left out without a word", (quick,), ledger, ("        if (receivers is null)\n            return;\n", "        if (receivers is null || !receivers.Has(claim.Feed))\n            return;\n")),
        change("teller.told_before_it_is", "A telling counts as told before anybody has it", (quick,), teller,
               ("        var why = await courier.SendAsync(", "        await outbox.ToldAsync(telling);\n        var why = await courier.SendAsync(")),
        change("teller.aside_in_silence", "A telling is set aside and the log says nothing", (quick,), teller, ("                NotToBeTold(log, feed, telling.EventId, telling.Attempt, why);", "                _ = why;")),
        change("teller.one_loop_for_all", "One loop tells all receivers in turn, and one that hangs holds up the others", (quick,), worker,
               ("var tell = teller?.Feeds.Select(feed => LoopAsync(() => teller.TellOnceAsync(feed), stop)) ?? [];",
                "var tell = teller is null ? [] : new[] { LoopAsync(async () => { var any = false; foreach (var feed in teller.Feeds) any |= await teller.TellOnceAsync(feed); return any; }, stop) };")),
        change("teller.not_inside", "The API with the worker inside writes what is to be told and never tells it", (steps,), api, ("                teller: Teller.For(receivers, pool, settings, services.GetRequiredService<ILogger<Teller>>()),", "                teller: null,"), steps="test_telling_1"),
        change("one.receiver_of_no_feed", "With the worker inside, a receiver for a feed that does not exist does not stop the start", (quick,), api, ("receivers.Feeds.Any(name => feeds.Find(name).Name.Length == 0)", "receivers.Feeds.Any(name => name.Length == 0)")),
        change("courier.another_id", "Each try has an id of its own, so a receiver cannot know a repeat", (quick,), courier, ('var name = id.ToString("D");', 'var name = Guid.NewGuid().ToString("D");')),
        change("courier.another_body", "Each try has bytes of its own", (quick,), courier,
               ("        var signatures = string.Join(", "        body = [.. body, .. System.Text.Encoding.ASCII.GetBytes(\" \" + time)];\n        var signatures = string.Join(")),
        change("courier.old_time", "Every try is signed with the same old time, which a careful receiver refuses", (quick,), courier, ("_clock.GetUtcNow().ToUnixTimeSeconds()", "1_790_000_000L")),
        change("courier.a_redirect_is_a_yes", "A redirect counts as taken", (quick,), courier, ("answer.IsSuccessStatusCode ?", "(int)answer.StatusCode < 400 ?")),
        change("courier.follows_redirects", "A redirect is followed, to wherever the receiver says", (quick,), courier, ("AllowAutoRedirect = false,", "AllowAutoRedirect = true,")),
        change("courier.reads_the_answer", "The whole answer is read, however long it is", (quick,), courier, ("HttpCompletionOption.ResponseHeadersRead", "HttpCompletionOption.ResponseContentRead")),
        change("courier.uses_a_proxy", "A proxy of the environment connects for us, and the address is never looked at", (quick,), courier, ("UseProxy = false,", "UseProxy = true,")),
        change("courier.first_address_takes_all", "An address that never answers takes the whole try, and the next one is not tried", (quick,), courier, ("            share.CancelAfter(_timeout / (some.Count + 1));\n", "")),
        change("courier.every_address", "Every address of a name is tried, however many it says", (quick,), courier, (".Take(MostAddresses)", ".Take(100)")),
        change("watch.orphans_in_silence", "What nobody can send is set aside without a line for it", (quick,), watch, ("                NotToBeTold(log, aside.Feed, aside.EventId, aside.Attempts, aside.Reason);", "                _ = aside;")),
        change("watch.nobody_counted", "Nobody says what waits for a feed without a receiver", (quick,), watch, ("                WaitingForNobody(log, feed, count);", "                _ = count;")),
        change("watch.aside_not_counted", "What is set aside is not counted, so a worker that died before saying so leaves it in silence", (quick,), watch, ("                SetAsideAndWaiting(log, feed, count);", "                _ = count;")),
        change("watch.sets_aside_at_the_start", "The look at the start sets aside, after a long stop, what another copy may be about to send", (quick,), watch, ("        if (setAside)\n", "        if (setAside || _known.Length > 0)\n")),
        change("watch.nobody_told_in_silence", "A worker without receivers does not say that nobody is told", (quick,), watch, ("            NobodyIsTold(log);", "            _ = log;")),
        change("watch.not_in_the_worker", "The worker does not look at what waits in silence", (steps,), program,
               ("        builder.Services.AddSingleton(services => new TellingWatch(pool, receivers, settings, services.GetRequiredService<ILogger<TellingWatch>>()));\n", ""), steps="test_telling_16"),
        change("watch.too_soon", "What nobody here can send is set aside after the first wait, although all tries take far longer", (quick,), settings, ("Enumerable.Range(1, TellAttempts - 1)", "Enumerable.Range(1, 1)")),
        change("watch.no_floor", "With one try, what nobody here can send is set aside before another copy could send it", (quick,), settings, ("Math.Max((TellLease + TellLook).Ticks, ", "Math.Max(0L, ")),
        change("teller.never_asks", "Nobody asks whether tellings can be written, and the worker ends at the first one", (quick,), teller, ("        var why = await (Ask ?? outbox.WhyNotReadyAsync)();", "        string? why = null;\n        await Task.Yield();")),
        change("teller.yes_for_ever", "A yes is never asked again, and a right that is taken back uses up the tries of orders", (quick,), teller, ("(_ready.Result ? settings.TellLook : settings.TroubleDelay)", "(_ready.Result ? TimeSpan.MaxValue : settings.TroubleDelay)")),
        change("teller.doubt_changes_nothing", "An error that says something is missing does not make the worker look", (quick,), teller, ("                _ready = null;\n", "                _ = _ready;\n")),
        change("teller.an_order_pays", "An order whose telling cannot be written pays with a try", (quick,), worker, ("            teller.Doubt();\n            if (await teller.ReadyAsync())", "            if (await teller.ReadyAsync())")),
        change("watch.fails_in_silence", "The look fails for as long as the database is in trouble, and no line says so", (quick,), worker,
               ("                if (!failing)\n                    LookFailed(log, problem);\n", "")),
        change("watch.works_again_in_silence", "Nobody says that the look works again", (quick,), worker, ("                        LookWorks(log);", "                        _ = log;")),
        change("teller.takes_when_not_ready", "Events are taken although their tellings cannot be written, and their tries are used up", (quick,), worker, ("        if (teller is not null && !await teller.ReadyAsync())\n            return false;\n", "")),
        change("courier.any_headers", "Headers of any length are taken", (quick,), courier, ("MaxResponseHeadersLength = 8,", "MaxResponseHeadersLength = 64,")),
        change("courier.any_address", "An address is connected to whatever it turns out to be", (quick,), courier,
               ("if (addresses.Length == 0 || !addresses.All(address => plain ? _thisMachine && IPAddress.IsLoopback(address) : Receivers.IsPublic(address)))", "if (addresses.Length == 0 || plain && !_thisMachine)")),
        change("courier.one_good_address_is_enough", "A name with one public address among private ones is connected to", (quick,), courier, ("!addresses.All(address =>", "!addresses.Any(address =>")),
        change("receivers.cloud_identity", "The address where a cloud says who the program is counts as public", (quick,), receivers, ("                || (b[0] == 169 && b[1] == 254)\n", "")),
        change("receivers.own_network", "An address of a network of one's own counts as public", (quick,), receivers, ("return !(b[0] is 0 or 10 or 127 ||", "return !(b[0] is 0 or 127 ||")),
        change("receivers.in_the_clear", "An address without encryption is taken", (quick,), receivers, ("        if (url.Scheme != Uri.UriSchemeHttps)\n", "        if (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)\n")),
        change("receivers.this_machine_for_all", "A build that is meant to be used takes an address on this machine", (quick,), receivers, ("url.Scheme == Uri.UriSchemeHttp && thisMachine && here", "url.Scheme == Uri.UriSchemeHttp && here")),
        change("receivers.any_name", "A receiver for GitHub's feed, which nothing is decided about, is taken", (quick,), receivers, ("            if (entry.Feed.StartsWith(Core.Feeds.GitHubPrefix, StringComparison.Ordinal))\n", "            if (entry.Feed.Length == 0)\n")),
        change("receivers.tries_too_soon", "Eight tries are over within minutes", (quick,), settings, ("Math.Pow(4, Math.Clamp(attempt, 1, 12) - 1)", "Math.Pow(1, Math.Clamp(attempt, 1, 12) - 1)")),
        # The program "roles".
        change("roles.renames_the_stock", "The app may change which items there are, and whose", (quick,), roles, ('("stock", "select, update (pieces)")', '("stock", "select, update")')),
        change("roles.adds_to_the_stock", "The app may put new items into the stock", (quick,), roles, ('("stock", "select, update (pieces)")', '("stock", "select, insert, update (pieces)")')),
        change("roles.may_rewrite_a_telling", "The app may change what is told, and to whom", (quick,), roles, ('("outbox", "select, insert (feed, shop, event_id, number, body), update (state, attempts, due_at, token, reason, told_at, aside_at)")', '("outbox", "select, insert (feed, shop, event_id, number, body), update")')),
        change("roles.may_add_a_told_telling", "The app may add a telling that counts as told already", (quick,), roles, ('"select, insert (feed, shop, event_id, number, body), update (state,', '"select, insert, update (state,')),
        change("roles.may_delete", "The app may delete what has arrived", (quick,), roles, ('("inbox", "select, insert, update")', '("inbox", "select, insert, update, delete")')),
        change("roles.keeps_what_was_there", "A right that the app had before stays", (quick,), roles, ('        await Run($"revoke all on all tables in schema public from {app}");\n', "")),
        change("roles.the_migration_s_own_table", "The app may read the migration's own table", (quick,), roles, ('        ("orders", "select, insert"),\n', '        ("orders", "select, insert"),\n        ("schema_files", "select"),\n')),
        change("roles.forgets_a_table", "A table of the migrations is not in the list, and the app is refused there", (quick,), roles, ('        ("totals", "select, insert, update"),\n', "")),
        change("roles.tables_not_the_migration_s", "The migration may not make tables, so the administrator's are the only ones", (quick,), roles, ("grant usage, create on schema public to", "grant usage on schema public to")),
        change("roles.administrator_in_the_database", "The administrator makes the roles in the platform's database, where Azure's functions are not", (quick,), roles,
               ('As(setting, Admin, "postgres", AdminClient)', "As(setting, Admin, Database, AdminClient)")),
        change("roles.grants_as_the_administrator", "The grants are given as the administrator, not as the owner of the tables", (quick,), roles,
               ("As(setting, Migration, Database, MigrationClient)", "As(setting, Admin, Database, AdminClient)")),
        change("roles.one_token_for_both", "The administrator signs in with the migration's token", (quick,), roles,
               ('As(setting, Admin, "postgres", AdminClient), As(setting, Admin, Database, AdminClient)', 'As(setting, Admin, "postgres", MigrationClient), As(setting, Admin, Database, MigrationClient)')),
        change("roles.unquoted", "Names are written into SQL without quotes, and Azure's names with '-' break it", (quick,), roles, ('? $"\\"{name}\\""', '? name')),
        change("roles.app_may_not_look_in", "The app's right to look into public is given by the migration, which cannot, and nobody hears that", (quick,), roles,
               ('; grant usage on schema public to {Quoted(plan.App)}{usage}"', '{usage}"')),
        change("roles.with_a_password", "roles signs in with a password where the setting says so", (quick,), roles,
               ('is { Length: > 0 } way && way != "entra"', 'is { Length: > 0 } way && way == "never"'), ('"PLATFORM_DATABASE_SIGN_IN" => "entra",', '"PLATFORM_DATABASE_SIGN_IN" => setting("PLATFORM_DATABASE_SIGN_IN"),')),
        change("roles.identities_swapped", "The migration's role is known by the app's identity, and the app's by the migration's", (quick,), roles,
               ("(plan.Migration, plan.MigrationObject), (plan.App, plan.AppObject)", "(plan.Migration, plan.AppObject), (plan.App, plan.MigrationObject)")),
        # The receiver on AWS.
        change("aws.id_from_the_header", "On AWS a delivery is kept under the id that came with it, which nobody signed", (quick,), aws,
               ("arrival = new Arrival(Convert.ToHexStringLower(SHA256.HashData(request.Body)), now, Run.Read(request.Body, now), null);", "arrival = new Arrival(delivery.Id, now, Run.Read(request.Body, now), null);")),
        change("aws.any_signature", "On AWS GitHub's signature is not looked at", (quick,), aws, ("if (!delivery.IsSignedBy(", "if (request.Body.Length < 0 && !delivery.IsSignedBy(")),
        change("aws.any_origin", "On AWS every page may read the newest runs in a browser", (quick,), aws, ("settings.Origins.Contains(origin)", "origin.Length > 0")),
        change("aws.the_other_cloud", "The receiver on AWS lets a site of another cloud read it", (quick,), aws_settings, ("\n                || !uri.Host.EndsWith(\".cloudfront.net\", StringComparison.Ordinal)", "")),
        change("aws.any_front_door", "On AWS any page whose name ends like the front door's may read the newest runs in a browser", (quick,), aws_settings,
               ("if (origin is FrontDoor.Origin or OwnName)", 'if (origin.EndsWith("oplf.dev", StringComparison.Ordinal))')),
        change("aws.another_copy_s_name", "On AWS the Azure copy's name under the front door may read the newest runs", (quick,), aws_settings,
               ('public const string OwnName = "https://aws.oplf.dev";', 'public const string OwnName = "https://azure.oplf.dev";')),
        change("aws.no_vary", "On AWS a cache may give one origin's permission to another", (quick,), aws, ('new List<(string, string)> { ("vary", "Origin"), ', "new List<(string, string)> { ")),
        change("aws.every_time", "On AWS each question reaches the store", (quick,), aws, ("(_current.Result.Text is null ? Failed : Fresh)", "TimeSpan.Zero")),
        change("aws.says_the_body", "On AWS the log says what the body said", (quick,), aws, ('$"{settings.Feed} {arrival.Fingerprint}: {taken}', '$"{settings.Feed} {System.Text.Encoding.UTF8.GetString(request.Body)}: {taken}')),
        change("aws.forgets_the_rest", "On AWS and Google the last refusals wait for another delivery", (quick,), aws,
               ("            SayRefused();\n", "            if (request.Path != \"/live.json\")\n                SayRefused();\n")),
        change("aws.a_line_for_each", "On AWS and Google anybody can fill the log", (quick,), aws, ("clock.GetElapsedTime(then) < Pause", "clock.GetElapsedTime(then) < -Pause")),
        change("aws.rank_unpadded", "The attempt is written without zeros in front, so attempt 10 counts less than attempt 2", (quick,), store, ("{run.Attempt:D4}", "{run.Attempt}")),
        change("aws.not_once", "DynamoDB keeps the same body twice", (quick,), dynamo,
               ('''new() { Put = new Put { TableName = table, Item = Delivery(arrival), ConditionExpression = "attribute_not_exists(pk)" } };''', "new() { Put = new Put { TableName = table, Item = Delivery(arrival) } };")),
        change("aws.backwards", "On DynamoDB a run moves back", (quick,), dynamo, ('ConditionExpression = "attribute_not_exists(pk) OR attribute_not_exists(#rank) OR #rank < :rank"', 'ConditionExpression = "attribute_not_exists(pk) OR attribute_not_exists(#rank) OR #attempt > :attempt"')),
        change("aws.not_counted", "On DynamoDB a delivery that says something older is not counted", (quick,), dynamo, ('UpdateExpression = "ADD seen :one",', 'UpdateExpression = "ADD seen :zero",'), ('ExpressionAttributeValues = new() { [":one"] = new() { N = "1" } },', 'ExpressionAttributeValues = new() { [":zero"] = new() { N = "0" } },')),
        change("aws.forks_shown", "On DynamoDB the runs of a fork's pull request are shown", (quick,), dynamo, ("if (run.FromFork)\n", "if (run.FromFork && run.Id < 0)\n")),
        change("aws.gives_up_on_a_conflict", "When two copies write one run at once, the one that DynamoDB cancelled is lost", (quick,), dynamo, ("const int Tries = 5;", "const int Tries = 1;")),
        change("aws.ping_twice", "On DynamoDB a ping or a body set aside is kept twice", (quick,), dynamo,
               ('await client.PutItemAsync(new PutItemRequest { TableName = table, Item = Delivery(arrival), ConditionExpression = "attribute_not_exists(pk)" }, cancel);', "await client.PutItemAsync(new PutItemRequest { TableName = table, Item = Delivery(arrival) }, cancel);")),
        change("aws.made_up_names", "On AWS every made-up feed is a line of its own in the log", (quick,), aws,
               ('var key = (feed == settings.Feed ? feed : "a feed that does not exist", reason ?? result);', 'var key = (feed, reason ?? result);')),
        change("aws.keeps_a_broken_reading", "On AWS a reading of the newest runs that ran out of time stops the page for good", (quick,), aws, ("(!_current.IsCompletedSuccessfully || ", "("),
               ("        catch (Exception problem)\n        {\n            // Any reason, also a time", "        catch (Exception problem) when (problem is not OperationCanceledException)\n        {\n            // Any reason, also a time")),
        change("aws.reasons_swapped", "On DynamoDB the reasons of a cancelled transaction are read the other way round", (quick,), dynamo,
               ("when (Reason(problem, 0) == Failed)\n        {\n            return Taken.Already;\n        }\n        catch (TransactionCanceledException problem) when (Reason(problem, 1) == Failed)",
                "when (Reason(problem, 1) == Failed)\n        {\n            return Taken.Already;\n        }\n        catch (TransactionCanceledException problem) when (Reason(problem, 0) == Failed)")),
        change("aws.handler_renamed", "The handler is renamed, and Lambda no longer finds the one that the stack names", (quick,), "src/Platform.Lambda/Entry.cs", ("public async Task<Stream> HandleAsync(Stream input)", "public async Task<Stream> HandleEventAsync(Stream input)")),
        change("aws.oldest_first", "On DynamoDB the page gets the oldest runs", (quick,), dynamo, ("ScanIndexForward = false,", "ScanIndexForward = true,")),
        # The receiver on Google.
        change("google.not_once", "Firestore keeps the same body twice", (quick,), firestore,
               ('            ["update"] = new JsonObject { ["name"] = $"{_root}/{Deliveries}/{arrival.Fingerprint}", ["fields"] = fields },\n            ["currentDocument"] = new JsonObject { ["exists"] = false },',
                '            ["update"] = new JsonObject { ["name"] = $"{_root}/{Deliveries}/{arrival.Fingerprint}", ["fields"] = fields },')),
        change("google.backwards", "On Firestore a run moves back", (quick,), firestore, ("string.CompareOrdinal(rank, Rank.Of(run)) < 0", "!string.Equals(rank, Rank.Of(run), StringComparison.Ordinal)")),
        change("google.blind_write", "On Firestore a run is written whatever it became since it was read", (quick,), firestore,
               ('var unchanged = known is null ? new JsonObject { ["exists"] = false } : new JsonObject { ["updateTime"] = known["updateTime"]!.GetValue<string>() };', "var unchanged = new JsonObject();")),
        change("google.not_counted", "On Firestore a delivery that says something older is not counted", (quick,), firestore, ('["increment"] = new JsonObject { ["integerValue"] = "1" }', '["increment"] = new JsonObject { ["integerValue"] = "0" }')),
        change("google.seen_lost", "On Firestore a newer delivery writes the whole run, and the count starts again", (quick,), firestore, ('            ["updateMask"] = new JsonObject { ["fieldPaths"] = new JsonArray([.. Fields.Select(field => JsonValue.Create(field))]) },\n', "")),
        change("google.forks_shown", "On Firestore the runs of a fork's pull request are shown", (quick,), firestore, ("        if (!run.FromFork)\n", "        if (!run.FromFork || run.Id > 0)\n")),
        change("google.gives_up_on_a_conflict", "When two requests write one run at once, the one that Firestore refused is lost", (quick,), firestore, ("const int Tries = 5;", "const int Tries = 1;")),
        change("google.refused_is_already", "On Firestore every refused commit counts as a body that was already here", (quick,), firestore,
               ('        if (await GetAsync($"{_root}/{Deliveries}/{arrival.Fingerprint}", cancel) is not null)\n            return Taken.Already;\n        return null;', "        return Taken.Already;")),
        change("google.oldest_first", "On Firestore the page gets the oldest runs", (quick,), firestore, ('["direction"] = "DESCENDING"', '["direction"] = "ASCENDING"')),
        change("google.says_google_s_words", "On Google an error says what Firestore's answer said", (quick,), firestore,
               ('status is { Length: <= 40 } && status.All(c => c is >= \'A\' and <= \'Z\' or \'_\') ? status : "UNKNOWN"', 'status ?? "UNKNOWN"'),
               ('            status = error?["status"]?.GetValue<string>();', '            status = error?["message"]?.GetValue<string>() ?? error?["status"]?.GetValue<string>();')),
        change("google.the_other_cloud", "The receiver on Google lets a site of another cloud read it", (quick,), google_settings,
               ('                || !(uri.Host.EndsWith(".web.app", StringComparison.Ordinal) || uri.Host.EndsWith(".firebaseapp.com", StringComparison.Ordinal)))', ")")),
        change("google.front_door_by_http", "On Google the front door may also read the newest runs over plain http", (quick,), google_settings,
               ("if (origin is FrontDoor.Origin or OwnName)", 'if (origin is FrontDoor.Origin or OwnName or "http://oplf.dev")')),
        change("receiver.asks_again", "A body that a receiver on AWS or Google sent to its store already is asked for again, each time paid", (quick,), aws,
               ("Known(arrival.Fingerprint) ? Taken.Already :", "arrival.At == DateTimeOffset.MinValue ? Taken.Already :")),
        change("google.every_time", "On Google each question reaches Firestore, and each is paid", (quick,), google_settings, ("TimeSpan.FromSeconds(10)", "TimeSpan.Zero")),
        change("google.whole_body", "On Google a body of any size is read whole", (quick,), google_server, ("        var most = Limits.BodyBytes + 1;", "        var most = int.MaxValue;")),
        change("google.header_once", "On Google a header that came twice counts as the first", (quick,), google_server, ("string.Join(',', values.ToArray())", "values.ToArray()[0]!")),
        change("google.never_again", "On Google a secret that could not be read is never tried again", (quick,), google_server, (" && clock.GetElapsedTime(_failedAt) >= Pause", " && false")),
        change("google.forgets_at_the_end", "On Google a copy that is stopped keeps the last refusals to itself", (quick,), google_server, ("SayRefused(all: true)", "SayRefused(all: false)")),
        # GitHub's deliveries and the page "live".
        change("github.any_signature", "GitHub's signature is not looked at", (quick, steps), "src/Platform.Core/GitHub.cs",
               ("right |= CryptographicOperations.FixedTimeEquals(Of(secret, body), Signature);", "right |= Signature.Length > 0;"), steps="test_github_1"),
        change("github.half_the_signature", "Half of GitHub's signature is enough", (quick,), "src/Platform.Core/GitHub.cs",
               ("CryptographicOperations.FixedTimeEquals(Of(secret, body), Signature)", "CryptographicOperations.FixedTimeEquals(Of(secret, body).AsSpan(0, 16), Signature.AsSpan(0, 16))")),
        change("github.ordinary_comparison", "GitHub's signature is compared byte by byte, and how long that takes tells how much was right", (quick,), "src/Platform.Core/GitHub.cs",
               ("CryptographicOperations.FixedTimeEquals(Of(secret, body), Signature)", "Of(secret, body).AsSpan().SequenceEqual(Signature)")),
        change("github.any_secret", "The secret of a shop opens GitHub's feed", (quick,), feeds,
               ("public Feed FindGitHub(string name) => Find(name) is { Scheme: Scheme.GitHub } feed ? feed : _nobody;", "public Feed FindGitHub(string name) => Find(name);")),
        change("github.by_the_headers", "GitHub's way, which has no time to check, is taken by any feed that sends its headers", (quick, steps), receiver,
               ("if (feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal))", "if (request.Headers.ContainsKey(\"x-hub-signature-256\"))"), steps="test_github_1"),
        change("github.any_name", "Any feed may have a name of GitHub's", (quick,), feeds,
               ("if (feed.Name.StartsWith(GitHubPrefix, StringComparison.Ordinal) != (feed.Scheme == Scheme.GitHub))", "if (!feed.Name.StartsWith(GitHubPrefix, StringComparison.Ordinal) && feed.Scheme == Scheme.GitHub)")),
        change("github.kind_from_the_body", "What kind an event is comes from its body", (quick,), worker,
               ("claim.Feed.StartsWith(Feeds.GitHubPrefix, StringComparison.Ordinal) ?", "claim.Body.AsSpan().IndexOf(\"workflow_run\"u8) >= 0 ?")),
        change("github.id_from_the_header", "A delivery is kept under the id that came with it, which nobody signed", (quick, steps), receiver,
               ("Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))", "delivery.Id"), steps="test_github_1"),
        change("run.any_future", "A run may say that it changed in the future, and then nothing can come after it", (quick,), "src/Platform.Core/Run.cs", ("\n        && moment <= now.AddHours(1)", "")),
        change("run.fork_is_ours", "A run of a fork's pull request counts as one of the repository's own", (quick,), "src/Platform.Core/Run.cs", ("headName.GetString() != name", "headName.GetString() is null")),
        change("run.any_name", "A name of a workflow may hold signs that hide or turn text", (quick,), "src/Platform.Core/Run.cs",
               ("Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse)", "rune.Value > 0")),
        change("live.any_origin", "Every page may read the newest runs in a browser", (quick,), "src/Platform.Api/LiveFeed.cs", ("if (origins.Contains(origin))", "if (origins.Count > 0 && origin.Length > 0)")),
        change("live.no_vary", "A cache may give one origin's permission to another", (quick,), "src/Platform.Api/LiveFeed.cs", ('        response.Headers.Vary = "Origin";\n', "")),
        change("live.every_time", "Each question reaches the database, also after it failed", (quick,), "src/Platform.Api/LiveFeed.cs",
               ("clock.GetElapsedTime(_current.Result.At) >= (_current.Result.Text is null ? Failed : Fresh)", "_current.IsCompleted")),
        change("live.says_why", "When the database is away, the answer says why", (quick,), "src/Platform.Api/LiveFeed.cs",
               ('            response.Headers.CacheControl = "no-store";\n            return;', '            response.Headers.CacheControl = "no-store";\n            await response.WriteAsync(problem?.Message ?? "");\n            return;')),
        change("ready.every_time", "Each question about readiness reaches the database, one after the other", (quick,), "src/Platform.Api/Readiness.cs", ("_current.Result.Ready ? Yes : No", "TimeSpan.Zero")),
        change("ready.not_shared", "Those who ask about readiness at once do not wait for one question", (quick,), "src/Platform.Api/Readiness.cs", ("(_current.IsCompleted && (", "!_current.IsCompleted || ((")),
        change("ready.no_as_long", "A database that is back is noticed as late as one that is lost", (quick,), "src/Platform.Api/Readiness.cs", ("_current.Result.Ready ? Yes : No", "Yes")),
        change("ready.yes_for_ever", "A lost database is not noticed: the yes is kept for hours", (quick,), "src/Platform.Api/Readiness.cs", ("Yes = TimeSpan.FromSeconds(5);", "Yes = TimeSpan.FromHours(5);")),
        change("ready.waits_as_long", "Those who ask about readiness are not answered after their time", (quick,), "src/Platform.Api/Readiness.cs", ("(await question.WaitAsync(Longest, clock)).Ready", "(await question).Ready")),
        change("ready.never_cancelled", "A question about readiness that has had its no is not cancelled", (quick,), "src/Platform.Api/Readiness.cs", ("over.CancelAsync()", "Task.CompletedTask")),
        change("ready.cancelled_early", "A slow first question about readiness is cancelled before it can finish", (quick,), "src/Platform.Api/Readiness.cs", ("Given = TimeSpan.FromSeconds(12);", "Given = TimeSpan.FromSeconds(5);")),
        change("ready.not_said_ending", "Nothing says that a cancelled question about readiness does not end", (quick,), "src/Platform.Api/Readiness.cs", ("if (!ended.IsCompleted)", "if (ended.IsFaulted)")),
        change("ready.another_beside_it", "Another question about readiness is asked while the one before is still ending", (quick,), "src/Platform.Api/Readiness.cs", ("_ending is { IsCompleted: false }", "_ending is { IsCompleted: false, IsCompletedSuccessfully: true }")),
        # How it is run.
        change("migrate.takes_any_change", "A file of tables may change after it was applied", (quick,), "src/Platform.Data/Migrator.cs", ("else if (known != hash)", "else if (known.Length == 0)")),
        change("ready.without_its_tables", "It says that it is ready without its tables", (quick,), "src/Platform.Data/Inbox.cs", ("select exists (select from inbox)", "select 1")),
        change("ready.without_a_database", "It says that it is ready without a database", (quick,), "src/Platform.Api/Readiness.cs", ("return (false, clock.GetTimestamp());", "return (true, clock.GetTimestamp());")),
        change("build.faults_for_everybody", "The build for production can be killed by a setting", (steps,), "Directory.Build.props",
               ("    <TargetFramework>net10.0</TargetFramework>\n", "    <TargetFramework>net10.0</TargetFramework>\n    <Faults Condition=\"'$(Faults)' == ''\">true</Faults>\n"), steps="production"),
    ]


class Copy:
    """A copy of everything that is or could be committed. The mistakes go there and never into the original."""

    def __init__(self, folder, python, dynamo, firestore):
        self.folder, self.python, self.dynamo, self.firestore, self.last = folder, python, dynamo, firestore, ""
        names = subprocess.run(["git", "ls-files", "--cached", "--others", "--exclude-standard", "-z"], cwd=ROOT, check=True, stdout=subprocess.PIPE).stdout.decode().split("\0")
        for name in filter(None, names):
            if (ROOT / name).is_file():
                (folder / name).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(ROOT / name, folder / name)
        # The copy of the crash tests starts with the environment of this one.
        self.environment = {key: value for key, value in os.environ.items() if not key.startswith(("PLATFORM_", "GITHUB_STEP_SUMMARY"))} | {"DOTNET_NOLOGO": "1"}

    def run(self, words, where=".", **more):
        done = subprocess.run(words, cwd=self.folder / where, env=self.environment | more, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace", timeout=900)
        self.last = done.stdout
        return done.returncode, done.stdout

    def build(self, *what):
        for part, faults in what:
            out = [] if part == "tests" else ["--output", f"build/{'faults' if faults else 'release'}/{part}"]
            project = "tests/Platform.Tests" if part == "tests" else f"src/Platform.{part.capitalize()}"
            code, text = self.run(["dotnet", "build" if part == "tests" else "publish", project, "--configuration", "Release", "--verbosity", "quiet", "--artifacts-path", f"build/{'f' if faults else 'r'}",
                                   *(["-p:Faults=true"] if faults else []), *out])
            if code:
                raise ValueError("it does not build:\n" + "\n".join(sorted({line for line in text.split("\n") if "error" in line})[:5]))

    def quick(self, postgres, sql, classes=()):
        """One run of the C# tests, of all or of some classes: the exit code, what was printed, and what failed."""
        more = {"PLATFORM_SQL": str(sql)} if sql else {}
        more["PLATFORM_TEST_DATABASE"] = postgres.dotnet("postgres", "postgres", postgres.password)
        # The store on AWS is tested against DynamoDB Local, as quick.sh does: without it the unchanged copy fails.
        more["PLATFORM_TEST_DYNAMODB"] = self.dynamo.address
        # And the store on Google against Firestore's emulator.
        more["PLATFORM_TEST_FIRESTORE"] = self.firestore.address
        only = [word for name in classes for word in ("-class", f"Platform.Tests.{name}")]
        code, text = self.run(["dotnet", "build/f/bin/Platform.Tests/release/Platform.Tests.dll", "-noColor", *only], **more)
        # Not in the log, because one of the tests is about a table that is not there.
        said = "\n".join(line for line in text.split("\n") if not line.startswith("{"))
        if sql and NOT_EVEN_SQL.search(said):
            raise ValueError("the SQL does not even run: " + NOT_EVEN_SQL.search(said).group())
        return code, text, re.findall(r"^ +Platform\.Tests\.(\w+)\.(\w+).*\[FAIL\]\n((?: {6}(?!Stack Trace:).*\n)*)", text, re.MULTILINE)

    @staticmethod
    def said_by(failed):
        # All of them, each with its reason: the first one to fail need not be the one that is about this mistake.
        reasons = {}
        for place, name, reason in failed:
            reasons.setdefault(f"{place}: {name.replace('_', ' ')}", " ".join(reason.split())[:110])
        return "; ".join(f"{test} ({reason})" for test, reason in reasons.items()).replace("|", "/") or None

    def narrow(self, classes, postgres, sql=None):
        """What some classes noticed, or None. None says nothing about the mistake: they may be gone or renamed."""
        try:
            code, text, failed = self.quick(postgres, sql, classes)
        except ValueError:
            # SQL that does not run: the whole suite says so.
            return None
        only_assertions = bool(failed) and all(reason.lstrip().startswith("Assert.") for _, _, reason in failed)
        sound = code == 1 and "Errors: 0," in text and "threw in InitializeAsync" not in text
        return self.said_by(failed) if sound and only_assertions else None

    def test(self, group, postgres, steps="", sql=None, classes=()):
        """Runs one group of tests. Returns None if all passed, and otherwise what noticed the mistake."""
        more = {"PLATFORM_SQL": str(sql)} if sql else {}
        if group == "quick":
            if classes and (noticed := self.narrow(classes, postgres, sql)):
                return noticed
            code, text, failed = self.quick(postgres, sql)
            # A database that did not come up would look as if everything had noticed it.
            if "threw in InitializeAsync" in text or bool(failed) != bool(code) or (not failed and not re.search(r"Total: [1-9]\d\d, Errors: 0, Failed: 0, Skipped: 0", text)):
                raise ValueError(f"the tests did not run as they should:\n{text[-2000:]}")
            return self.said_by(failed)
        words = [self.python, "-m", "pytest", "-q", "-x", "-p", "no:cacheprovider", "--tb=short", "--no-header"]
        words += ["test_storm.py", "-s"] if group == "storm" else ["test_steps.py", *(["-k", steps] if steps else [])]
        code, text = self.run(words, "crash", **more, **(STORM if group == "storm" else {}))
        if code == 0:
            return None
        # A test that broke has noticed nothing. Only a test that looked and saw something wrong counts.
        why = re.findall(r"^E +(?:AssertionError: )?(after \d+ seconds still not: .*|assert .*)$", text, re.MULTILINE)
        failed = re.search(r"^FAILED test_\w+\.py::(.+?)(?: - .*)?$", text, re.MULTILINE)
        if code != 1 or not failed or not why or NOT_A_FINDING.search(why[-1]):
            raise ValueError(f"the tests did not run as they should:\n{text[-3000:]}")
        if group == "storm":
            counted = re.findall(r"^\| \*\*(.+?)\*\* \| ([1-9]\d*) \|$", text, re.MULTILINE)
            return f"the storm ({', '.join(f'{what.lower()}: {times}' for what, times in counted) or why[-1][:90]})"
        # With the reason, so that everybody can see if it is the right one.
        return f"{failed.group(1).replace('_', ' ')}: {why[-1][:90]}".replace("|", "/")


def chosen(words):
    everything = [*wrong_sql(), *wrong_code()]
    if not words:
        return everything
    if part := re.fullmatch(r"(\d+)/(\d+)", words[0]):
        number, of = int(part[1]), int(part[2])
        if not 1 <= number <= of:
            raise SystemExit(f"there is no part {words[0]}")
        shares = parts.share(everything, of, parts.hints(), parts.times())
        parts.check(everything, shares)
        return shares[number - 1]
    unknown = set(words) - {wrong.name for wrong in everything}
    if unknown:
        raise SystemExit(f"not known: {', '.join(sorted(unknown))}")
    return [wrong for wrong in everything if wrong.name in words]


def main(words):
    todo, hints = chosen(words), parts.hints()
    parts.check(todo, [todo])
    rows, missed, tried = [], [], []
    if words and "/" in words[0]:
        # Every part has to print the same number and the same list.
        everything = sorted(one.name for one in chosen([]))
        print(f"Part {words[0]}: {len(todo)} of {len(everything)} mistakes. The list: {hashlib.sha256(' '.join(everything).encode()).hexdigest()[:12]}.", flush=True)
    postgres, dynamo, firestore = Postgres(), DynamoLocal(), FirestoreEmulator()
    with tempfile.TemporaryDirectory(prefix="wrong-") as folder:
        try:
            postgres.start()
            dynamo.start()
            firestore.start()
            copy = Copy(pathlib.Path(folder).resolve(), sys.executable, dynamo, firestore)
            everything = [(part, faults) for faults in (True, False) for part in ("api", "worker")]
            copy.build(("tests", True), *everything)
            start = time.monotonic()
            for group, steps, classes in parts.unchanged(todo, hints):
                if classes:
                    # Any end but 0 stops here: a class that cannot run alone would later seem to notice every mistake.
                    code, _, failed = copy.quick(postgres, None, classes)
                    noticed = (copy.said_by(failed) or f"{classes[0]} ends with {code}") if code else None
                else:
                    noticed = copy.test(group, postgres, steps)
                if noticed:
                    raise SystemExit(f"The unchanged copy already fails, so nothing can be proven. {noticed}\n{copy.last[-4000:]}")
            print(f"The unchanged copy passes. ({time.monotonic() - start:.0f} s)", flush=True)

            # The wrong SQL first, because it needs no new build.
            for wrong in sorted(todo, key=lambda one: not one.text):
                start, built = time.monotonic(), 0.0
                path = copy.folder / wrong.file
                before = path.read_text(encoding="utf-8")
                try:
                    sql = None
                    if wrong.text:
                        sql = copy.folder / "build" / "sql"
                        shutil.rmtree(sql, ignore_errors=True)
                        shutil.copytree(copy.folder / "db", sql)
                        (sql / path.name).write_text(wrong.put_into(before), encoding="utf-8")
                    else:
                        path.write_text(wrong.put_into(before), encoding="utf-8")
                        release = [(part, False) for part in ("api", "worker")] if "production" in wrong.steps else []
                        copy.build(*([("tests", True)] if "quick" in wrong.noticed_by else []), *([("api", True), ("worker", True)] if wrong.noticed_by != ("quick",) else []), *release)
                        built = time.monotonic() - start
                    for group in wrong.noticed_by:
                        noticed = copy.test(group, postgres, wrong.steps, sql, hints.get(wrong.name, ()))
                        rows.append((wrong.what, noticed or f"**nothing in {group}**"))
                        if not noticed:
                            missed.append(f"{wrong.name}: {group} did not notice it")
                except ValueError as problem:
                    rows.append((wrong.what, f"**not valid**: {str(problem).splitlines()[0]}"))
                    missed.append(f"{wrong.name}: {problem}")
                finally:
                    path.write_text(before, encoding="utf-8")
                tried.append(wrong.name)
                print(f"{wrong.name}: {'; '.join(noticed for what, noticed in rows if what == wrong.what)} (build {built:.0f} s) ({time.monotonic() - start:.0f} s)", flush=True)
        finally:
            postgres.remove()
            dynamo.remove()
            firestore.remove()

    missed += [f"{one.name}: it was not tried" for one in todo if one.name not in tried]
    text = f"### {len(todo)} mistakes, one at a time\n\n| Mistake | Noticed by |\n|---|---|\n" + "".join(f"| {what} | {noticed} |\n" for what, noticed in rows)
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8") as file:
            file.write(text + "\n")
    print(f"\n{len(todo)} mistakes, {len(missed)} of them not noticed as they should be.")
    for line in missed:
        print(line)
    return 1 if missed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
