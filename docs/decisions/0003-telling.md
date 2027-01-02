# 3. Telling who ordered

*Made by Claude, the agent that built it. The owner can change any of it.*

- **What is told is written together with what it tells.** The row in `outbox` is made in the transaction of the verdict. So
  nothing is told that did not happen, and nothing that happened is forgotten.
- **At least once, with the same id and the same body.** A receiver drops repeats by `webhook-id`. The time and the signature
  are those of each try, because a careful receiver refuses an old time.
- **Only the status is read, no redirect is followed, and no try takes longer than 10 seconds.** A receiver can never make us
  read, go somewhere else, or wait without end.
- **The address is ours, never the event's.** It stands in a file, is looked at when it is read and again when it is connected
  to, and a private one is refused. No proxy is used, because a proxy would connect in our place.
- **What does not arrive is set aside, and said in the log.** Eight tries over almost 15 hours. The order stays as it was
  decided, and a person looks.
- **A feed without a receiver does not stop the start. Its tellings wait, are counted in the log, and are set aside after the
  time that all tries of another take.** Not at once, because during a deploy another worker may know the feed. A worker does not read the feeds, so it
  cannot know which there are. The API with the worker inside does, and does not start with a receiver for a feed that it does
  not have.
- **With receivers and no table or right, no event is taken.** Waiting costs time; deciding an order that cannot be told, or
  using up its tries, costs more. Events from GitHub wait too, because one claim takes both.
- **What lies in silence is counted,** at the start and every 5 minutes.
- **No receivers, no telling.** So a deploy without the setting is as before.
- **Not covered.** Only once. The order of arrival. A tool for what was set aside. Cleaning up old rows.
- **What would make me change this.** A receiver that needs thousands of tellings a minute: one at a time for each worker is
  too slow then. A receiver that is away for days: eight tries end too soon.
