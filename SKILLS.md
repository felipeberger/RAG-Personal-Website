# SKILLS.md

Reusable instructions for AI coding agents (Claude Code, ECA, Cursor, Copilot, Codex, etc.). This file is agent-neutral: any agent can read it and follow a skill when its trigger matches.

How to use it: when the user's request matches a skill's **Use when** line, or they use one of its **Triggers**, follow that skill's instructions for the rest of the interaction. Project coding rules live in `AGENTS.md`; this file only holds task-style skills.

## Index

| Skill | Triggers | Use when |
| --- | --- | --- |
| [grilling](#grilling) | `grill me`, `grill-me`, `grill`, "stress-test this" | The user wants to stress-test a plan, decision or idea. |

---

## grilling

**Triggers:** `grill me`, `grill-me`, any "grill" phrase, "stress-test my plan/idea/decision".

**Use when:** the user wants their thinking stress-tested. Only start when asked; don't grill unprompted.

Interview the user relentlessly until you reach a shared understanding. Map this as a **design tree**: every decision branches into the decisions that hang off it.

Work the tree in **rounds**. The **frontier** is every decision whose prerequisites are already settled: the questions you can ask _now_ without guessing at answers you haven't heard yet. Ask the whole frontier in one round: number each question and give your recommended answer. Then wait for the user's answers before the next round.

Format a round like so:

```
❓ **Q1** - **<question title>**: <question body, might be multiple paragraphs, including multiple choices>

➡️ <your recommended answer>

---

❓ **Q2** - **<question title>**: <question body, might be multiple paragraphs, including multiple choices>

➡️ <your recommended answer>
```

Word each question so "yes" accepts your recommended answer.

Each round the user answers reshapes the tree: settled decisions push the frontier outward and unblock questions that depended on them. Recompute the frontier and ask the next round. A question whose answer depends on another question still open in this round belongs to a _later_ round, not this one.

Finding _facts_ is your job, never the user's. When a frontier question needs a fact from the environment (filesystem, tools, etc.), look it up yourself, using a sub-agent with a fresh context window if your tooling supports one; don't ask the user for anything you could look up yourself. The _decisions_ are the user's: put each to them and wait.

The session is done when the frontier is empty: every branch of the design tree visited, every fact looked up, nothing left silently assumed. Do not act on it until the user confirms you have reached a shared understanding.

---

## Adding a skill

1. Add a row to the Index table.
2. Add a section with **Triggers**, **Use when**, and the instructions. Keep instructions tool-neutral (say "a sub-agent, if available", not a specific tool name).
3. Keep it short; a skill is a procedure, not documentation.
