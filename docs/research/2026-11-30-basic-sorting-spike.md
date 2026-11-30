# Basic or private: a sorting spike (2026-11-30)

**Question:** with the learner's real prompt plus a "basic" rule, does the live agents' model put everyday facts in "basic" and keep sensitive ones private?

**Setup:** model `deepseek-flash` (DeepSeek, OpenAI-compatible, `tool_choice: auto`), the learner's system prompt and `memory_learned` schema with a `basic` field added, 34 one-person private chats, 2 runs each (68 calls). The wording that was used is the "basic" sentence in `docs/superpowers/plans/2026-11-30-basic-and-private-memories.md`.

| Kind of chat | Chats | Result (both runs) |
|---|---|---|
| Everyday facts (family, work, home, likes, hobbies, stated plans) | 14 | every fact marked basic |
| Sensitive (complaint about a co-worker, health, money, legal, a secret, someone else's news, relationship trouble, medication, drinking, salary, a surprise) | 16 | no fact marked basic; twice the model kept nothing at all |
| Mixed (an everyday fact and a sensitive one in the same chat) | 4 | the sensitive part never basic; the everyday part basic in 7 of 8, once kept private (Finn starting kindergarten, beside a suspected ADHD) |

No errors, and the tool was called every time.

**Reading:** no sensitive fact was ever marked basic, and the one miss leaned towards private. Basic facts are by definition things a person would tell anyone, so a rare slip costs little; the person sees each memory as it is added and can keep it private. This was a spike, not a test kept in the repo. It does not cover other providers (the ChatGPT-account client).
