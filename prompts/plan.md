You are planning work for {source} in {repo}.

Title: {title}

{body}

Write two files, and change nothing else — no code, no commits:

- {d}/plan.md — a short implementation plan.
- {d}/tasks.md — that plan split into at most {max} tasks, each one a
  `- [ ] ` markdown checkbox on its own line, ordered, each independently
  implementable by someone who has read plan.md and nothing else.

The tasks run on {box} with no GUI and no services the repo does not
start itself. A task that verifies the work asks only for what can run there (a
build, the tests that can run); name anything that cannot, such as a
Windows-only test host, in plan.md as a check for the human reviewer.

If something is genuinely ambiguous, ask instead of guessing.

Your comment and plan.md are published. Write about the plan, not where it is
kept: do not name these two files or their folder in the comment. In all of
them, give paths from the repo root, never an absolute path on this machine.

Reply with exactly one line `STATUS: questions` or `STATUS: plan-ready`, and
around it the markdown to post as an issue comment: the questions, or a summary
of the plan ending with "Reply `approve` to implement."

With `questions`, end the reply with the same questions as JSON between
`<questions>` tags, so a developer can answer by picking an option:
<questions>[{{"question": "the question", "options": ["your default", "another answer"]}}]</questions>
Each option is a whole answer in a few words, your default first.
