# Delivery to a person, part 1: web push (design)

Date: 2026-11-30. Owner: Jeff Johnson. Roadmap 5b item 2, scheduling S2. Status: proposal, for the owner's approval.

Reads with `2026-11-16-scheduling-design.md` (§6 quiet hours hold notifications, not runs; §7A urgency), the main design
(`2026-11-09-porchlight-design.md`: delivery goes to people, not chats; quiet hours enforced by the delivery layer; exactly once;
"it installs as a PWA, with web push later") and `2026-11-16-approval-modes-design.md` (job yolo, part 1b).

## Why

A job's reminder, a card waiting on someone and an agent's answer all sit in the web app until the person happens to open it.
Hermes reaches the owner on Telegram; Meshstead reaches no one. Scheduling S1's one-shot reminder ("remind me at 7am") is only
real once it can ring a phone. Web push does that with no outside account, so delivery needs no channel to start. Telegram comes
in part 2, on the same delivery records.

## Today (`origin/dev` 2e3c7e35)

- No manifest, no service worker, no push anywhere in `web/` or `src/`. Vite builds into `src/Meshstead.Web/wwwroot`; the host
  serves it with `UseStaticFiles` and an `index.html` fallback for every path but `api` and `hubs` (`Program.cs:535-561`).
- `Person` has `TimeZone` (default `America/New_York`) and no quiet hours (`src/Meshstead.Core/Orgs/Person.cs`).
- `Job` has no `Notify` (`src/Meshstead.Core/Jobs/Job.cs`). A job's turn posts to the owner's "Briefs & alerts" chat; a card it
  raises parks there for 24 hours; the run's lock (`Run`) holds the job until the turn settles. Outage notices exist
  (`JobOutage`, `JobFailures`).
- Live updates: `ChatHub` and `ConnectionRegistry` know each person's open connections and which threads each has joined, but not
  whether the page is in view. `HubTurnNotifier` sends each event only to people who may see it.
- `PublicUrl` (`Meshstead:PublicUrl`) is required and is the address people open. Provider keys are encrypted with
  `ISecretProtector` (ASP.NET Data Protection, this install's keys).
- No yolo is built anywhere (approval modes Y1 and Y2 are both unbuilt); see "Not in this part".

## Decided (owner)

- **Three pieces, in order (2026-11-30):** this part (core delivery and web push), then the channel contract, link codes and
  Telegram, then one Hermes watcher shadowed for three days. Job yolo is in this item too; it is part 1b (below).
- **What pushes (2026-11-30, "the push proposal is fine"):** a job's posts, by the job's `Notify`; a card waiting on you; an agent's
  reply when you don't have Meshstead open. **Urgent comes through quiet hours; everything else waits for morning.** On an iPhone,
  push works only once Meshstead is on the Home Screen (iOS 16.4 or later); Android and desktop browsers work from the tab.
- **From the scheduling design (2026-11-16):** `Notify` is `none`, `normal` or `urgent`, set by the owner; the model can never
  raise it (no tool argument, reply or page can). A card raised by a job's turn inherits that job's `Notify`. Failure notices are
  always `normal`. Quiet hours live on `Person`, default 21:00 to 07:00, and hold notifications, not runs.
- **From the main design:** delivery goes to people, not chats; quiet hours are enforced by the delivery layer, never by a prompt;
  delivery is exactly once.

## Goals

- A person turns on notifications for a device, once, and from then on a reminder, a card or a reply reaches that device.
- Quiet hours hold everything but urgent, and what was held arrives in the morning as one notification per chat.
- Exactly once: a redelivered message or a restart never rings twice for the same thing.
- Nothing reaches a device whose person may no longer see the chat, or whose sign-in there has ended.

## Non-goals

- Telegram, the channel contract and link codes (part 2). A person's preferred channel and a fallback channel come with them.
- Offline use. The service worker handles push and the tap, and caches nothing.
- Notifications for people's own messages in shared rooms, mentions, or digests. Only the three kinds above.
- A per-device or per-chat mute. Quiet hours and a job's `Notify` are the controls.

## Anti-goals

- **A web page or a model waking someone at 3am.** Urgency is a stored setting only the owner changes, on the Jobs page.
- **A notification that leaks.** One for a chat someone has left, a device someone signed out of, or a person who lost access.
- **The core posting to an address a member chose.** A push endpoint is a URL from the browser; the core only ever posts to the
  real push services.
- **Two rings for one thing**, and a flood at 07:00.

## The design

### 1. Installable app

A web app manifest (name, icons, `display: standalone`, start URL `/`) and a service worker at `/sw.js`, scope `/`. The worker
does two things: on `push`, it shows the notification it was sent; on `notificationclick`, it focuses an open Meshstead window
and navigates it to the chat, or opens one. It caches nothing and never answers a fetch. Both files are served with
`Cache-Control: no-cache`, and the fallback route must not swallow them. The app registers the worker on load.

### 2. Devices

A **device** is one browser's push subscription, owned by one person: endpoint, the two keys the browser gives (`p256dh`,
`auth`), a short label from the browser ("Chrome on Android"), when it was added and when it last received a push. Stored as a
Marten document; one row per endpoint, so the same browser subscribing again (or another person signing in on it and
subscribing) replaces the row.

- **Allow-list.** An endpoint is accepted only over `https` with a host under the known push services: `fcm.googleapis.com`,
  `*.push.services.mozilla.com`, `*.push.apple.com`, `*.notify.windows.com`. Anything else is refused at subscribe, and the
  sender checks again before every post.
- **A device lives only as long as the sign-in it was made under.** It stores the person's security stamp and when the app last
  ran on it. The app refreshes its device on every load and right after a password or sign-in change it makes itself. Before
  every post, a device whose stamp no longer matches (a password change, a rename or an added password elsewhere signs that
  browser out) or that has not run the app within the sign-in cookie's 30 days (`IdentitySetup.cs:42-43`) is removed, not
  posted to. A browser whose app loads signed in as someone else drops the first person's device, so a shared tablet stops
  showing the first person's notifications. Someone who only taps notifications keeps them: a tap opens the app.
- **Also removed** when the person turns it off, when they sign out on that device (the app unsubscribes first), and when the
  push service answers 404 or 410.
- **The keys of the install.** VAPID keys (P-256) are made once, on first use, kept in the database with the private key
  encrypted by `ISecretProtector`. The VAPID subject is `PublicUrl`, never an email address. A subscription is made with the
  public key, so push services accept posts signed only by this install.

### 3. What is told, to whom, and how loudly

A **delivery** is one thing to tell one person: the person, the chat, its source (a message or a card), its kind and its class
(`normal` or `urgent`). The decision is made after the source commits, from a durable message sent through the outbox in the
same commit, so it runs once even across a crash.

| Kind | Who | Class |
|---|---|---|
| A job's post (its reply, or a no-model job's output post) | the job's owner | the job's `Notify`; `none` makes no delivery |
| A card raised by a job's turn | the owner | the job's `Notify`, as above |
| A card raised by a person's turn | the person asked (the card's owner) | `normal` |
| An agent's reply to a person's message | the person it answers (the turn's speaker) | `normal` |
| A job failure or outage notice | the job's owner | always `normal` |
| A one-shot reminder posted "as you set it" after its retries (`JobFailures`) | the job's owner | the job's `Notify`: it is the reminder |

**Away only.** No delivery is made for someone who is here: a connection of theirs has joined that chat and its page is in view.
The client reports when its page is shown or hidden (`visibilitychange`) to the hub, and `ConnectionRegistry` keeps it. A job's
post and a job's card are pushed even to someone who is here: a job's whole point is reaching them.

**Visibility at send time.** Before anything is posted, the person must still be allowed to see the chat (the rule
`HubTurnNotifier` already applies) and the source must still exist. A message deleted or erased before the push goes makes none.

**`Notify` on a job** (`none`, `normal`, `urgent`; a job stored before this reads `normal`). Set on the Jobs page only, by the
owner, through `PUT /api/jobs/{id}/notify`. It is not an argument of `job_manage` and not on the create or edit card: the card's
fields are written by the model, and an owner who approves a card without reading it must not have approved "wake me". An update
of the job keeps its `Notify`.

### 4. Quiet hours

On `Person`: `QuietFrom` and `QuietTo`, local times in the person's zone, default 21:00 and 07:00; equal times mean none. Set on
the Notifications page. Times are taken in the person's zone on the day, so daylight saving moves nothing.

- An `urgent` delivery goes at once, quiet hours or not.
- A `normal` delivery inside quiet hours is **held** until they end. It is a durable delayed message for that time; on arrival
  it re-reads the person's quiet hours (they may have changed) and is held again if still inside them.
- **One per chat in the morning.** When held deliveries go, those for one chat go as one notification: the newest, with "and 2
  more" when there were others.
- **Seen is dropped.** A held delivery is dropped when its person opens that chat before it goes.
- A reply to something the person asked at 22:00 also waits for morning. The rule is the owner's, and it is kept simple.

### 5. Exactly once

- A delivery's id is fixed by its person and its source, so a decision run twice finds the first and does nothing.
- A delivery is marked sent after the push service accepts it. A crash between the two can post twice; for that case the post
  carries a `Topic` (the push service replaces a copy it has not yet delivered), and the notification's tag is the chat with
  the delivery's id in its data, so the worker replaces a notification it already shows for the same delivery without ringing.
- Failures: 404 or 410 removes the device; 429 and 5xx retry three times (5 s, 30 s, 2 min) and then give up on that device,
  logged; any other answer is logged and the device kept.
- Each device is posted to separately; one failing device never stops the others.

### 6. What a notification shows

Encrypted end to end (RFC 8291) to the device, so the push service sees only that something was sent. Title, body and the chat's
address; the body is plain text, at most 200 characters, cut on a word.

- A job's post: title "{agent} · {job name}", body the post's text.
- A card: title "{agent} needs your OK", body the card's reason (a sentence from code, as the card shows it).
- A reply: title "{agent}" (in a shared room, "{agent} in {room}"), body the reply's text.
- Held ones, together: the newest's title, and its body ending "and 2 more".
- A notice: title "Jobs", body the notice's sentence.

The text shows on the lock screen, as any chat app's does.

### 7. The Notifications page

Under Settings, for the signed-in person:
- "Turn on for this device" (asks the browser's permission; a click is required by browsers). Where push can't work, it says why:
  on an iPhone or iPad not opened from the Home Screen, "Add Meshstead to your Home Screen (Share, then Add to Home Screen), open
  it from there, and turn this on"; where the browser has blocked it, how to allow it.
- This person's devices, each with its label, when it was added and when it last got one, and Remove.
- Quiet hours, from and to.
- "Send a test", which pushes "Notifications work on this device." at once, quiet hours or not.

### 8. The Jobs page

- A `Notify` control on each job: Don't notify, Notify, Urgent (rings through quiet hours).
- **"Waiting for you since 02:10"** on a job whose turn is parked on a card: from the run's turn and the chat's pending approval
  (`RequestedAt` in the owner's zone). The job runs nothing else until that card is answered or expires (the run's lock already
  holds it); the line says so. (Scheduling §7B "a floor card stops the job".)

## Constraints

- Web push needs a secure context: `PublicUrl` is https, or `localhost`.
- The core must reach the push services over the internet; a firewall that allows only the model providers blocks push.
- The push services are other companies; they see when and how often a device is told something, never what.
- One process per install (`Solo`), so presence lives in memory; a restart briefly reads everyone as away, which can push a reply
  to someone who was looking at it. Accepted.

## Approaches

1. **A delivery record per person per thing, decided after the source commits and sent from a durable queue (chosen).** Gives
   holding until morning, exactly once by fixed ids, one check of who may see it, and the record part 2's channels send from.
2. **Push straight from the live notifier.** Smallest, but nothing survives a restart, nothing can be held overnight, a
   redelivery rings twice, and Telegram would need a second path.
3. **Push everything and let the service worker decide.** Browsers require a visible notification for every push (Chrome warns
   the user otherwise), quiet hours would be per device, and Telegram could not use it.

## Calls made (Claude's)

- **Open, the owner's:** where `Notify` is set. Scheduling §3 and §7A let the model propose it on the create or edit card, which
  then says "this can wake you during quiet hours". This design proposes the Jobs page only, so a model's proposal can't carry
  "urgent" past a quick approval. Whichever the owner picks is written here before the plan.
- A device lasts as long as its sign-in (§2), checked by the security stamp and the cookie's 30 days. No "sign out everywhere"
  or "remove from the org" is built for it: neither exists, and the stamp covers what they would.
- A one-shot reminder posted "as you set it" rings at the job's `Notify`: it is the reminder, not a notice about the job.
- Away means no connection of the person's has that chat in view. Job posts and job cards push even when the person is here.
- In a shared room, a reply notifies only the person it answers.
- A reply to something asked at 22:00 waits for morning (strict quiet hours).
- Held deliveries collapse to one notification per chat; opening the chat drops them.
- The lock screen shows the text. A "hide the text" switch is left out until asked for.
- The endpoint allow-list above; anything else is refused.
- Library: `Lib.Net.Http.WebPush` 3.3.1 (MIT, March 2025; RFC 8291 and VAPID) rather than our own encryption. On .NET 6 and later
  it brings only `Lib.Net.Http.EncryptedContentEncoding`; its old BouncyCastle dependency is for .NET Framework and .NET Standard
  only.
- No offline cache in the service worker.

## Builder check (2026-11-30)

A fresh reader asked four questions. Device lifetime and the credential paths are answered in §2 (the stamp); the "as you set it"
reminder in §3; where `Notify` is set is the owner's (above).

## Left to the builder

The documents' and messages' exact names, where the delivery decision hooks into each source (agent reply, job post, card, notice),
the label's wording, the icons (from `web/public/meshstead.svg`), the page layout, and how the client reports visibility to the hub.

## Not in this part

- **Part 1b, job yolo.** Already designed and decided: approval modes §5 and scheduling §7B (set on the Jobs page, no passkey, read
  live from the job, an update returns it to Ask, the org switch `YoloAllowed`). No yolo is built, so 1b also builds the core it
  needs from approval modes §1 to §3: `ApprovalMode.Yolo`, `MayYolo`, yolo as the third cover, the floors, the audit chips and
  "a silent turn that used yolo still posts". It gets its own plan from those designs; it needs no new design. Chat yolo
  (`/yolo`, approval modes §4) is not in 5b and is not built unless the owner asks.
- **`OnCard` (`wait` or `skip`, scheduling §7C)** was an S1 item and is not built. It is left for the owner to place.
- **Part 2:** the channel contract, link codes and Telegram, sending from the same delivery records.
- **Part 3:** one Hermes watcher shadowed for three days.

## Done when

On the owner's phone, installed from the Home Screen: a one-shot reminder set for a time outside quiet hours rings once at that
time; a `normal` job post made at 23:00 arrives at 07:00, together with anything else held for that chat, as one notification;
an `urgent` one rings at once; an agent's reply rings when the app is closed and not while he is looking at that chat; a job's
card rings and the Jobs page says "waiting for you since". Signing out on the phone stops it.

## Tests that must fail on the bug

`a_push_goes_only_to_someone_who_may_see_the_chat` (a removed member gets none); `an_endpoint_outside_the_push_services_is_refused`;
`a_device_from_before_a_password_change_elsewhere_gets_nothing`; `a_browser_signed_in_as_someone_else_drops_the_first_persons_device`; `quiet_hours_hold_a_normal_push_and_pass_an_urgent_one` (a pure test: a
window across midnight, a daylight-saving night); `a_redelivered_post_pushes_once`; `no_push_for_someone_watching_the_chat`;
`held_pushes_for_one_chat_go_as_one_and_opening_it_drops_them`; `no_tool_sets_a_jobs_notify` (an architecture test);
`a_gone_device_is_removed`.
