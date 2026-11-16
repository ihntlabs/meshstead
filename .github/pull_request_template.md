## What this changes, and why

<!-- One short paragraph: what a person or an operator will notice. -->

## Wolverine idiom review (required before merge)

This repository is meant to be a showcase of idiomatic Wolverine and Marten. A change is not reviewed until this section is filled in by someone other than its author. Departing from an idiom is allowed when it has to be, but it is a finding until the reason is written down.

**Critter Stack skills and Wolverine docs consulted** (skill names, or doc pages):

**Shapes this change uses, and where the skills recommend them:**

| Shape (handler, endpoint, return type, persistence, message, test helper) | Skill and section, or doc page |
|---|---|
| | |

**Departures from the idiom** (write `None` if there are none). Each one also has a `// Idiom deviation: <why>` comment at the code:

| Where (file:line) | What we do instead | Why it has to be | Judged by |
|---|---|---|---|
| | | | |

**Reviewer's idiom verdict:** <!-- "No departures", or "departures explained and accepted" with the reviewer's one-line reason. A reviewer who has not read the skills for the shapes used cannot give this verdict. -->

## Tests

<!-- Counts from the full suites at the head commit; for security, persistence or locking paths, the mutation proofs (each RED must name a relevant test). -->

## Deploy notes

<!-- Prompt-head change (a cache miss on deploy)? Settings or `.env` keys? Migrations? Rollback notes. -->
