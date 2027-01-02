# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```
dotnet run --project server/Rookery.Tests                          # the whole test suite (asserts, no framework, no network)
dotnet run --project server/Rookery.Tests -- copilot               # the real Copilot CLI in a hostile worktree, on a fake model (no key)
dotnet run --project server/Rookery.Tests -- opencode              # the same for the real OpenCode CLI
dotnet run --project server/Rookery                                # webhook + portal on 127.0.0.1:$PORT (default 8787)
npx smee-client --url https://smee.io/<ch> --target http://127.0.0.1:8787/
dotnet run --project server/Rookery -- owner/repo 12               # dry run: plan issue 12 as if just labelled
dotnet run --project server/Rookery -- owner/repo 12 approve       # dry run: run the task loop, push, open the draft PR
dotnet run --project server/Rookery -- owner/repo 12 use sqlite    # dry run: anything else is fed back as a developer reply
dotnet run --project server/Rookery -- owner/repo 12 @rookery-agent check the migration   # dry run: review PR 12
```

The server needs the .NET 11 SDK to build, and the `gh`, `claude` and `openssl` CLIs on PATH.
`ROOKERY_HOME` is the folder with `.env`, `ui/`, `prompts/`, `docs/`, `agents/` and `skills/`
(default: the binary's own folder); set it to the repo root for the commands above, except the
tests, which find it. The local CLI is in `cli/` (Rust, `docs/cli.md`):
`cargo test --manifest-path cli/Cargo.toml` runs the same `fixtures/` as the server's tests, so
run both after changing `prompts/` or `fixtures/`. A release is a tag `rookery-cli-v<version>`
(bump `cli/Cargo.toml` first): `.github/workflows/release.yml` builds the binaries and installers
with `cargo-dist` (`dist-workspace.toml`; after a config change run `dist generate`, never edit
`release.yml` by hand), then `publish-crates.yml` publishes `rookery-cli` to crates.io
(`CARGO_REGISTRY_TOKEN` secret). The dry-run forms go through the same `Flows.Handle()` as the webhook; only the
transport differs, so use them instead of standing up smee to test a change.

`.env` is gitignored and required at startup: `Config` reads it, and `WEBHOOK_SECRET` from the
environment, in its static initialisers. `server/Rookery.Tests/Program.cs` sets the environment
_before_ anything touches `Config` for that reason — keep that ordering if you add tests.
`server/golden/` runs the dry-run forms on a sandbox repo with a fake `claude`; see its header.

## Architecture

One project, `server/Rookery`, one namespace (`Rookery`: `Bugs.Frames()` finds our own frames by
it), files grouped in folders: `Web/` (HTTP, sign-in, API, stats, the webhook), `Flows/` (one file
per flow, plus `Queues` and `Notes`), `Agent/` (the `claude` call, providers, steering), `Git/`
(GitHub, repos, worktrees), `Core/` (config, db, processes, startup, bugs, texts). `Type.Member`
below is `Type.cs` in one of them. Everything HTTP is on one Kestrel (`Server.Listen()`): the
webhook (POST on `/`: `Webhook.Signed()` checks the HMAC, `Webhook.Take()` runs once GitHub has its
answer, drops a repeated `X-GitHub-Delivery` via `Webhook.Fresh()` and never blocks on a job), GitHub sign-in, the JSON
API, the static `ui/` files and the product docs (`docs/*.md` at `/docs/<name>.md`, rendered
by `ui/docs.html`, written in STE-style English). `Web.Route()` is the whole non-webhook app as a function of
the request, which is how the tests drive it. The webhook hands jobs to `Queues.Submit()`, which
puts each on its repo's own queue; a repo's `Queues.Work()` thread starts on its first job and
ends when the queue is empty, both under one lock, so a job never lands on a worker that is
leaving. Repos run in parallel, but within a repo it is still one job at a time — deliberate,
since two jobs on one issue would race on its worktree and labels.

**The local CLI** (`cli/`, the `rookery` binary) is a second pipeline: the same flow on a local
repo, with no GitHub, no App and no account. It compiles in `prompts/` and `agents/` + `skills/`
(`build.rs`, `ROOKERY_SRC`): from the repo root here, from `cli/embed/` in the packaged crate,
which the publish job copies in. So a flow change is made on both sides, and `fixtures/` holds them
together. Items are numbered per repo in `<git-common-dir>/rookery/` (state, `runs.jsonl`, notes);
worktrees under `~/.rookery/worktrees/`; it never pushes. What it ports and drops is in
`docs/cli.md`.

**This repo is the orchestrator, never the target** — one exception: `BUG_REPO` (`.env`, unset = off) may be this repo, so `Bugs.Report()` files orchestrator bugs on it with `rookery:trigger` and it plans its own fix in `$WORKSPACE/repos/…`, never in the running checkout (a human still approves and merges). `Config.Repos` maps `owner/name` → base branch
and is never written to disk: `Repos.Sync()` rebuilds it at startup from the App's installations
(`default_branch` is the base) — only the listing: a repo already cloned is live with no call of
its own, a new one gets an `onboard` job (clone + labels) like an install event — and `installation` / `installation_repositories` events
keep it current — `Webhook.Enqueue()` adds or drops the repo at once and queues an `onboard` /
`offboard` job on that repo's queue, so a trigger that arrives while the clone is still
being made is queued behind it. Clones live at `$WORKSPACE/repos/<owner>_<repo>`; `Ctx` (repo, issue number,
clone path, base branch) is threaded through every function. Each issue gets its own
`git worktree` at `$WORKSPACE/<owner>_<repo>/issue-<n>` on `feature/issue-<n>`, so two
repos can share an issue number.

**Retention.** A closed PR from the bot on `feature/issue-<n>` removes that worktree
(`Repos.DropWorktree()`); a repo leaving the installation removes its clone and all its
worktrees (`Repos.Offboard()`). Both refuse — log and skip — when `Repos.Unpushed()` finds a branch
with commits on no remote-tracking ref. The push goes to a URL, which updates no such
ref, so `Implement.Run()` records `refs/remotes/origin/<branch>` itself right after it.
`Repos.Offboard()` also deletes the repo's notes (below).

**Repo memory.** One notes file per repo at `Config.MemoryFile()` =
`$WORKSPACE/memory/<owner>_<repo>.md`, never in the target repo. After every
plan/reply/implement/pr-review job that ends `ok` or `failed` (not cancelled), `Flows.Handle()`
submits a `memory` job to the repo's queue → `Notes.Remember()`: `Notes.Digest()` reads that job's
`claude` steps back from their transcripts (`$CLAUDE_CONFIG_DIR/projects/*/<sid>.jsonl`, found by the
`sid` each `claude` step logs) and keeps tool calls, failed calls' first lines and each last
reply — never file contents or successful output — up to `digest_cap` (`prompts/defaults.json`); one `memory_slot` call
(haiku, `--max-turns 1`, `--tools ""`, empty temp cwd, no plugin, `remember.md` prompt) returns the
notes between `<notes>` tags; the orchestrator checks the `STATUS` and writes the file. Notes over
`memory_cap` get `memory_rewrites` `rewrite.md` calls (same slot, key `memory-rewrite`), then are cut
at the last line break under the cap: length never fails the job. A failed check keeps the old
notes; a memory job never comments or sets a label.
`Steering.Pin()` reads the file into the job's `Memory` (`Shell.Active[repo]`), logs its size and sha in the `base` step,
and `Claude.Run()` appends it (`memory-note.md`) between `CLAUDE.md` and the slot instructions; if the
three would pass 64 KB, the notes are left out for that job, never failing it. `MEMORY=0`
turns off reading and writing. The portal's `GET`/`DELETE /api/repos/<o>/<r>/memory` shows
and clears them (clear needs `GitHub.CanWrite()`).

**State lives on GitHub and in the target repo, not here.** The `rookery:*` labels _are_ the
state machine (`GitHub.Phases`), advanced only via `GitHub.SetPhase()`, which removes stale phase labels.
Per-issue files can live in `agent-plans/<n>/` inside the target repo — `plan.md`, `tasks.md`,
`decisions.md` — and are committed and pushed with the change so they land in the PR. A repo
with `local_plans` on (the default) keeps them at `Config.WtRoot()`'s `plans-<n>/` instead (`Plan.Dir()`): never committed,
passed to `claude` by `--add-dir`, the plan call keeps nothing in the worktree, removed with the
worktree. Wherever an issue's plan already is wins, outside first; `Plan.Frozen()` restores `tasks.md`
around the review, `after` steps and follow-ups, since git cannot revert it out there.

**Repo settings.** `RepoSettings` (`local_plans` on, `review_prs` off), one JSON row
`repo:<owner/repo>` in `settings`, read by `Db.RepoSettings()`, set by
`POST /api/repos/<o>/<r>/settings` (`GitHub.CanWrite()`), dropped by `Repos.Offboard()`. Not in
`workflow.json`: `Webhook.Enqueue()` reads `review_prs` on the webhook thread, with no fetch. Nothing
local persists between runs: Claude session ids are `Py.Uuid5("repo#n/key")`, so re-running
the same issue resumes the same session. The review and `after` steps pass `perJob: true`,
which adds the job id: they re-run whole on every approve, and a resumed one repeats its last
verdict instead of looking again.

Flow: label `rookery:trigger` → `Plan.Run()` (`rookery:planning`) → either `rookery:awaiting-input`
(a reply re-enters `Plan.Run(resume: true)`, same session) or `rookery:awaiting-approval` → an
`approve` comment from someone with write access → `Implement.Run()` → `rookery:reviewing` → `rookery:done` /
`rookery:changes-wanted` (a `changes-needed` verdict) / `rookery:error`.

**Follow-up.** Once the PR is open (`rookery:done` / `rookery:changes-wanted`, or `rookery:error`
so a failed follow-up can be asked again), a `continue` job whose comment is a `Texts.Mention()` runs
`FollowUp.Run()` (`act` `follow-up`); anything else there does nothing. `Flows.Handle()` routes in order — `Texts.Approves()` → `Implement.Run()`, `awaiting-*` → `Plan.Run()`,
then the mention — reading the phase when the job runs, not when the comment came. It 👀s the
comment, needs an open PR on `feature/issue-<n>` (else `FollowUp.NoPr`), fetches its head and moves the
worktree up to it with `--ff-only` (never `Worktrees.Worktree()`, whose `-B` would reset the branch; a
missing worktree is re-added at the PR head; diverged raises, never forces). Base is merged
(`#<n> merge <base>`, by the orchestrator) only when the PR is `CONFLICTING` / `BEHIND` or the
note names base, so a question stays a question; conflicted files go into `follow-up.md` with the
merge left in progress. One `claude` call, slot `task`, key `follow-up`, `perJob: true`,
replies `follow_verdicts`; the worktree holds it to that: `answered` is reverted
(`Plan.RevertAll()`) and invalid with conflicts open, `changed` is refused while a
conflicted file holds a `Texts.Conflict` marker, then committed (the merge commit, or `#<n>
follow-up: <note>`), with `tasks.md` restored so a follow-up adds no tasks. Any raise aborts
the merge and reverts the worktree. HEAD past `origin/feature/issue-<n>` → `Implement.Publish()`
(`Implement.Run()`'s tail: `after` steps, review, push, the sections as a comment on the open PR);
else the answer goes on the issue, phase unchanged.

**Follow-up on the PR (the server only, not the CLI).** A mention with a note on a PR
by `Config.Me` from `feature/issue-<n>` (`Webhook.IssueOf()`, a lookup only when the payload's author is
`Config.Me`) is a `continue` job for issue n with `Pr` set; without a note it is a `pr-review`, as on any
other PR. `Flows.Continue()` skips `Texts.Approves()` and `awaiting-*` when `Pr` is set, so nothing on a PR ever
approves or re-plans. `Ctx.Pr` sends every `GitHub.Comment()` of the job to the PR (`gh pr comment`);
phase labels and the run log stay the issue's. A change is told once, by `Implement.Publish()`'s sections.

**Named roles are plugin agents, `--agent rk:<name>`.** `planmaker` runs `Plan.Run()`,
`reviewer` runs the review pass, `scope-checker` is a built-in for an `after` check (no slot
uses it by default); implementation tasks deliberately run as _no_ agent — the
default harness plus the deny rules is the point. They live in `agents/*.md` (root, in the
native Claude Code agent format) and `Steering.Pin()` copies them into the job's plugin, where
`Steering.ParseAgent()` holds their frontmatter to `agent_keys`. Not `.claude/agents/*.md`:
`claude` runs with cwd set to the _target_ repo's worktree, so definitions in this repo
would never be discovered and writing them into the target would pollute it. Root, not
`.claude/`, so Claude Code does not load them as subagents for anyone working _on_ Rookery.
Both roles declare `model: opus` in their frontmatter; agentless task invocations pass
`--model sonnet` in `Claude.Run()` — a bad plan costs fifteen tasks of wrong code, grinding
through those tasks does not need the same model.

**Workflow slots.** `Claude.Run()`'s `slot` is `plan`, `task`, `review` or `pr-review`; each slot has an `agent`,
`skills` and `instructions`, from the target repo's `.rookery/workflow.json` on base with
`workflow` in `prompts/defaults.json` filling what it leaves out (the default enables no skills). Enabled skills are
named in the prompt (`use-skill.md`) — a skill that is merely installed almost never fires.
The repo's and owner's other skills (not the catalog's) are listed as an offer
(`offer-skills.md`), so a repo with skills but no `workflow.json` still gets them used.
`instructions` go into `--append-system-prompt` after `CLAUDE.md`, under the same 64 KB cap.
The catalog in `skills/` (see `skills/README.md`) is copied into the plugin only when a slot
names it; `.rookery/skills` beats `.claude/skills` beats the catalog, and the `base` step
logs the winner in `sources`. `.rookery/agents/*.md` (top level only) join the built-in
`agents/` in the plugin, and one with a built-in's name replaces that role; the `base` step
logs the repo's agents in `agents`.

**Owner defaults.** `<owner>/.rookery` (`Texts.Org`), when it is in `Config.Repos` (the App is installed
on it, and `REPOS_ONLY` lets it in), is a layer between the repo and the built-in:
`Steering.OrgOf()` fetches its base, and `Steering.Steer()` reads `workflow.json`, `agents/` and `skills/` from
its root at that sha. Its `workflow.json` is `Steering.Workflow()`'s `under`, so a repo's file falls
back to it key by key, and a repo's own `after` replaces the owner's list whole. Agents:
built-in < owner < `.rookery/agents`; skills: `.rookery/skills` > `.claude/skills` > owner >
catalog. Listed but not yet cloned fails the job ("still cloning"), never runs without it.
The `base` step logs `org` as `<owner>/.rookery@<sha>`. No owner-level `CLAUDE.md`.

**Config edits from the portal.** `POST /api/repos/<owner>/<repo>/config` (`GitHub.CanWrite()`)
→ `Steering.Propose()`: `Texts.ConfigFile` paths (`workflow.json`, `agents/<name>.md`) under
`Steering.ConfigDir()` — `.rookery/`, or the root of `<owner>/.rookery` — are committed off a freshly
fetched base in a throwaway `GIT_INDEX_FILE` (the clone's checkout and worktrees untouched),
`Steering.Steer()` on that sha validates that commit exactly as a job would, and only then is it pushed
to `rookery/config-<hex>` by URL and a PR opened. `Steering.ConfigFiles()` is the editor's starting
point, returned by the workflow GET even when the config does not validate. The GET also returns `under` (the owner's or built-in layer, minus `with`) so the portal's drag-and-drop builder can write only the keys that differ from it; the builder edits the same `workflow.json` draft as the editor, never anything else. It also returns `with` and `repos` (the builder's Repos shelf: same-owner repos in `Config.Repos` ∩ `Auth.Visible()`, minus home, `with` and `.rookery`), so a repo the user cannot see never shows.

**Cross-repo (`with`).** `.rookery/workflow.json`'s `with` (repo's own file only, never the
owner layer; ≤ `Steering.MaxWith` = 3, same owner, in `Config.Repos`, cloned — `Steering.Steer()` checks) lists
companions. The issue's repo is the home: its labels, comments, caps, provider, session and
memory run everything. `Steering.Pin()` reads each companion's base (`Steered.With`: repo, base, sha,
`CLAUDE.md`); `Worktrees.Mates()` turns it into companion `Ctx`s with the home's `n`. Each gets a
worktree `$WORKSPACE/<companion>/<home-name>-issue-<n>` on `feature/<home-name>-issue-<n>`
(`Worktrees.Tag()`, never `issue-<n>`: that is the companion's own issue), made by `Plan.Run()` and
`Implement.Run()` (`Worktrees.Worktree(m, c)`), brought to its PR head by `FollowUp.AtHead(m, c)` in `FollowUp.Run()`.
`Claude.Run()` adds each as `--add-dir`, its `CLAUDE.md` after the home's, and `with-repos.md`
(+ `with-plan.md`) to the prompt — never for `pr-review`. Companion skills/agents only add:
a name the home's assembly has stays the home's (`skipped`, logged), first in `with` wins.
`Implement.CommitAll()` commits each changed companion as `<home>#<n> …` (never `#<n>`), the home as
before; `Plan.RevertAll()` reverts every worktree after a check, the review and an answer
(paths `<repo>:<path>`); `Plan.Run()` reverts companions whole. `Implement.Publish()` pushes companions
with commits first, opens their draft PRs (`Part of <home>#<n>`, never `Closes`), lists them
under `## Companion PRs` in the home's, then edits new ones to name the home PR. Base merge
in a follow-up is home only. `Repos.DropWorktree()` finds companions on disk in every same-owner
repo, each behind `Repos.Unpushed()`. An issue or reply naming `<owner>/<name>` that `with` lacks
(`Texts.Named()`, a regex on `Texts.Unquoted()`): `Plan.Notice()` posts `Plan.NotListed` once per repo (hidden
`<!-- rookery:with … -->` marker) before the plan call, and the prompt gets `not-mounted.md`.
A companion's steps carry a `repo` key.

**`after` steps.** `workflow.json`'s `after` is up to `max_steps` = 5 steps, each an `agent`,
a `mode` (`check` or `write`, `modes`), `skills` and `instructions`; `Claude.Run()` takes the
`step` itself. `Implement.AfterSteps()` runs them in order between the task loop and the review
(`check.md` / `write.md`, key `step-<agent>`). A check's edits are reverted
(`Plan.RevertAll()`) and flag the run; a write step is committed as `#<n> step
<agent>` (`--allow-empty`) and skipped on re-approve once that subject is on the branch. A
reply outside the mode's `modes` pair, or a write step's `failed`, raises. Each step's reply
goes into the PR body as `## 🤖 <Agent> agent · <mode>` (the review as `## 🤖 Reviewer agent`); any check's `changes-needed` or reverted edit sets
`rookery:changes-wanted` like the reviewer's. The reviewer's own leftovers are reverted too, so no
later write step or task commits them. A branch touching `Steering.Steers` gets `Steering.ConfigWarning` at
the top of the PR body. Approving again after a run that opened the PR (a check flagged it)
posts that run's sections as a comment on the open PR, since `gh pr create` refuses a second.

`Implement.Run()` is the heart: loop the first unticked task in `tasks.md` → **a fresh Claude
session per task** (key `task-<i>`) → require `STATUS: task-done` → tick the checkbox →
`git commit` (`--allow-empty`, a verify task may change nothing) → next. `task-unverified`
(done, but a check it asks for cannot run on the box — e.g. a Windows-only test host) ticks
and commits the same, and its reply leads the PR body as `## ⚠️ Not verified here`; it is not
an error. `plan.md` tells the planner to ask only for checks the box can run. Fresh sessions keep context and cost flat regardless of issue size;
`decisions.md` is the only memory that crosses between tasks. A failure raises with everything
before it already committed, so commenting `approve` again resumes at that same task.

**PR review on request.** A second, smaller flow: a `pr-review` job, one advisory review
of any open same-repo PR. Triggers (`Webhook.Enqueue()`, each gated by `Webhook.May()` = not `Config.Me` and
`GitHub.CanWrite()`): a PR comment matching `Texts.Mention()` (`@AGENT_USER`, default `rookery-agent`, a
plain machine account with no token on the box; `Texts.Mention()` ignores quoted lines and code,
the rest of the comment is the note), the `GitHub.ReviewLabel` label, or a review request for
`AGENT_USER`; with `review_prs` on, also `opened` (`auto`, no `Webhook.May()`: a writer turned it on),
never on `Config.Me`'s PRs or a fork's. Any other PR comment is ignored, never a `continue` job (but see
"Follow-up on the PR"). `GitHub.Trigger` on a PR or `GitHub.ReviewLabel`
on an issue is a `wrong-label` job: a `PrReview.WrongLabels` comment and the label removed (`GitHub.Unlabel()`, REST: Ubuntu's gh 2.45 `gh pr edit` fails on classic Projects),
no run log, no `claude` call, no `Webhook.May()`. `PrReview.Run()` 👀s the
comment, refuses forks and closed PRs, fetches `refs/pull/<n>/head` into a
detached `pr-<n>` worktree (`PrReview.Worktree()`, always removed after), runs the `pr-review` slot
(`rk:pr-reviewer` by default, `Claude.Run()`'s `wt`), and posts `gh pr review --comment`. Its verdict is
`pr_verdicts` (`safe-to-merge` / `minor-changes` / `changes-needed`, the `STATUS` marker) and its
findings are JSON in `<review>` tags; `Review.Render()` writes the posted markdown (header, the
finding count before the summary, table, collapsed details) and cuts to `review_caps`, and a reply
off that shape, or `safe-to-merge` with a `high` finding, fails the job. Given the worktree, it
marks ❔ a finding whose `where` names a file or line not in it (`Review.Located()`) — flagged, never
dropped, so it renders before the PR worktree is removed. One bug in several places is one
finding. The implement-flow `reviewer` uses the same JSON and renderer
(`review_verdicts`: `review-ok` / `changes-needed`, a `###` header under `## 🤖 Reviewer agent`);
the `after` checks too (`check_verdicts`: `check-ok` / `changes-needed`, under the step's
header). A bad reply fails the job before the push, like a missing marker.
A note made only of `Texts.Asking` words ("review again", "PTAL") is no note.
`pr-review.md` carries the worktree's absolute path and `PrReview.Diff()`: the stat, then the diff
without lockfiles, cut at a file boundary before `diff_cap` with the rest named for `Read`.
The orchestrator runs it, so the operator's RTK hook (which drops hunk lines) never touches
it. The `posted` step records the PR's head; a trigger without a note at a head that an `ok`
job already posted at (`PrReview.ReviewedAt()`) makes no `claude` call, only an "Already reviewed"
comment. `PrReview.Cleanup()` removes the label / review request either way. Assigning `AGENT_USER` to an
issue is the same as `rookery:trigger`.

**Run log.** `Flows.Handle()` opens a `jobs` row per plan/reply/implement/pr-review/memory (`Db.Begin()`), and the
pipeline appends `steps` (phase, task i of N, each claude call with key/status/cost/sid, tick,
commit, push, PR, error) via `Db.Step()`, which is a no-op outside a job. An `error` step carries `type` and `trace` (the portal shows `trace` to `GitHub.CanWrite()` only), plus `frame` when `Bugs.IsBug()`: anything but a `RookeryException`. Those are `/admin.html`'s Failures, and `Bugs.Report()` files each once on `BUG_REPO` (fingerprint = type + our innermost frame's `File.cs:Method`, no line; a `bug:<fp>` settings row maps it to its issue, a closed one means a fresh issue; `Bugs.Cap` new a day, an "Again" comment at most hourly; only type, our frames, kind, act, build, job id — never the message; never raises). `Db.Finish()` sets
ok/failed/cancelled; a restart marks leftovers `interrupted`, and an interrupted implement or
follow-up gets `Startup.Interrupted` and `rookery:error`, since its stale phase label would take no `approve`. `Shell.Active[repo]` is the job a
worker is running — one per repo.

**Cancel.** `Shell.Sh()` with `track: repo` registers the process in `Shell.Active[repo]` under a lock;
`Shell.Cancel()` sets the flag and kills the tree (`pkill -s` on its session; on Windows `Process.Kill()`) under the same lock,
so a cancel can't land between the check and the start. `Db.CheckCaps()` refuses further
calls, and the job fails through the normal path with a "Cancelled … by @login" comment.

**Portal auth.** GitHub OAuth through the App (`CLIENT_ID`/`CLIENT_SECRET`, callback
`PUBLIC_URL/auth/callback`, a `state` cookie). The user's token lists their installations'
repos once at login and is dropped; the session row (keyed by sha256 of the cookie, 8h)
keeps that list. Visible = that list ∩ `Config.Repos`. Signing in again replaces the session with a
fresh list; the App's Setup URL is `/auth/login`, so an install does that by itself. POSTs
need the session's `X-CSRF-Token`.
Cancel needs `GitHub.CanWrite()`, the same check as `approve`. `REPOS_ONLY` limits an instance.
The Workflow view (`GET /api/repos/<owner>/<repo>/workflow`) runs `Steering.Steer()` — `Steering.Pin()`'s
fetch, checks and plugin assembly minus the job — into a temp dir, so the page and the next
run cannot disagree; an unseen repo is a 404. `Steering.Fetch()` holds a per-repo lock, since that
GET fetches from an HTTP thread while the repo's worker may be fetching. `GET /api/skills`
reads `skills/` plus the slot/source table in `skills/README.md`.
Stats (`GET /api/repos/<o>/<r>/stats?days=30|90|365`, `Auth.Visible()` only, read-only) is the
repo's first tab: `Stats.Repo()` fetches, then `Stats.History()` (`git log --no-merges --numstat`
on the clone, author names never emails), `Stats.GitHubs()` (repo facts, languages, and the bot share
from two `gh pr list --state merged` calls — PRs, since a squash changes Rookery's shas; a
failing part is `null`, never an error) cached 5 min per `(repo, days)` in `Stats.Cache` (a hit skips the fetch too),
and `Stats.RunLog()` (the `jobs`/`steps` rows in the window) read fresh. Nothing is stored. The
portal lands on the last-picked repo (`localStorage`), else the first; no repos at all shows
the install card instead of the runs list.
`GET /api/pulse` is the one `/api/` route with no session: `Stats.Pulse()`, instance-wide totals
for the landing page's band (repos, agents, skills, providers, issues, PRs, reviews, tasks, and
merged PRs from one GitHub search per owner, cached `Stats.PulseTtl`): counts only, never a repo,
owner, title, login or cost. No numbers, no band: the page never shows zeros it made up.
`Auth.Callback()` upserts the `users` row (first, last, sign-ins); `Startup.Recover()` seeds it once from
`sessions`. `/admin.html` (unlinked) is for `ADMINS` (`.env`, GitHub logins): `GET /api/admin`
lists providers, overrides, owners and users, `POST /api/admin/provider` sets the default or
one owner's override. For anyone else, signed in or not, every `/api/admin*` is a 404.

**Providers.** `Providers.For(repo)` → `(name, key id, key)` picks the backend behind every
`claude` call from `Config.Defaults.Providers` (`providers` in `prompts/defaults.json`, shared with the CLI's `rookery config`): the owner's own selected key (`key:<owner>` in `settings` → a
`keys` row), else `Providers.Fallback()`: the owner's `provider:<owner>` row, else — only for an owner in
`OWN` — the stored `provider` default, else `PROVIDER` (`.env`, default `claude`, the CLI's own
`/login`); else it throws `NoKeyException`. Per owner, never per actor. `Claude.Run()` reads it **once** and
passes it to `Providers.Env(name, key)`, `Providers.CostOf(output, name)` and its step, so a switch mid-call
cannot price the call with the wrong table. The
admin page stores only a `Providers.Ready()` provider (key in `Config.Keys`); a stored one whose key left
`.env` is logged at startup and fails that owner's calls, never falls back; the harness stays the `claude` CLI, so every
invariant holds. Another backend is an Anthropic-compatible endpoint: `Providers.Env()` gives
`ANTHROPIC_BASE_URL`, its key as `ANTHROPIC_API_KEY` and the `opus`/`sonnet`/`haiku` aliases'
models, passed as the call's `env` (none at all for `claude`, so its env is unchanged), through `sudo`
by the `env_keep` line (DEPLOY.md §5b). An unknown `PROVIDER` or a missing key fails startup.
The CLI prices every model as Claude, so `Providers.CostOf()` prices `modelUsage` from the provider's
`price` table, and a model not in it fails the call. The `base` and `claude` steps log
`provider`, and `key_id=<id>` on an owner's own key (never the key). `anthropic` is Claude by API key (`CLAUDE_API_KEY`, never `ANTHROPIC_API_KEY`,
which is popped so it cannot beat the `/login`): no `models`, no `price`, so `total_cost_usd` (on Copilot, its `copilot_*` tables).
The subscription runs only the owners in `OWN` (`.env`, unset = `ADMINS`): `Providers.Fallback()` never
gives `claude` to any other owner, `/api/admin/provider` refuses that override (422), and startup
logs an old one.

**Harnesses.** `Claude.Run()` is every agent call; which CLI runs it is a second axis next to the
provider: `claude` (default), `copilot` (`Agent/Copilot.cs`) or `opencode` (`Agent/OpenCode.cs`; both the server only, not the CLI in
`cli/`), on the same keys. `Providers.Harness()` reads from `settings` the owner's own `pick:<owner>`
(only while its own key is selected; set on the Keys page, `POST /api/keys/harness`, `Api.CanManage()`),
else the operator's `harness:<owner>`, else `harness` (`/admin.html`, `POST /api/admin/harness`). Both
refuse one that is not `Providers.Installed()` (422). The `claude` provider has no key, so it always runs on `claude`. `Steering.Pin()` fixes it
for the job (`Job.Harness`), and a resumed call stays where its `sid` last ran
(`Providers.HarnessOf()`): a session exists in one harness only. The `base` and `claude` steps log
`harness`. Copilot has no system prompt (what steers goes above the prompt, on stdin), no model
aliases (`copilot_models`) and no USD (`Copilot.Read()` prices every `session.usage_record` in its
session log with `copilot_price`, else `price`; an unknown model or no record throws). It reads far
more from a repo than `claude`, so each of these closes a hole a spike found, and none is optional:
a `COPILOT_HOME` per repo (`Config.CopilotHome()`), emptied but for the sessions before each call;
`settings.json` with hooks off, and off every listed skill that is not in the job's plugin; the plugin's
name random per call (`rk-<hex>`, the prompt's `` `rk: `` rewritten), since a repo's agent file
named `rk:planmaker` replaced ours; a tool allowlist; the same five deny rules; never `--add-dir`,
`--trust-folder`, `COPILOT_ALLOW_ALL` or `--enable-memory`. Before a new
version of the CLI, run the tests' `copilot` mode (`CopilotTests`, and in `run-as.sh` as the two
users): the real CLI, a repo full of hooks, MCP servers, skills, commands and agent files, and a
bare call first that shows the traps work.
OpenCode (v2, pinned to the version in DEPLOY.md; test mode `opencode`) follows the same rule, none of it optional: a home per repo
(`Config.OpenCodeHome()`), emptied but for its sessions before each call; the `OPENCODE_DISABLE_*`
switches, with config, skills and the role (`rk-role`) only from that home; our own plugin in it, which drops instruction
files found next to what the agent reads, drops tools off the allowlist, counts the tokens of every model call
(stdout has none for a compaction) and sets the real URL, so no plugin means no call; deny rules
after the allow rules, since the last match wins, and wider than claude's five because they match text;
a shell wrapper that takes the key out of the agent's commands and ends one after 10 minutes. `OpenCode.Read()`
prices with `copilot_price`, else `price`; no tokens throws.

**Owners' own keys.** A personal account adds keys for `anthropic`, `deepseek` or `glm` on the
portal's Keys page (`#keys`; `/api/keys*` in `Api.cs`, `Api.CanManage()` = the signed-in login *is*
the owner, of a repo in `Config.Repos`; orgs run on the operator's choice). The `keys` table holds each
key `Providers.Seal()`ed — `openssl enc -aes-256-cbc -pbkdf2 -a -A` with `KEY_SECRET` in that call's `env`, the key on
stdin, then HMAC-SHA256 over the ciphertext (encrypt-then-MAC) — plus `last4`; `Providers.Unseal()` checks
the MAC before it decrypts. The first key added is selected. No `KEY_SECRET`: adding is a 503 and
a selected key fails its owner's jobs. `Steering.Pin()`'s first line is `Providers.For()`, so a `NoKeyException`
fails start, reply, implement and pr-review jobs before any fetch, label or `claude` call;
`Flows.Handle()` posts `Flows.NoKeyIssue` (issue, with `rookery:error`) or `Flows.NoKeyPr` (`gh pr comment`), the
portal link not in a code block. Caps apply on an owner's key too. Known limits: an owner's key is in the agent's process env
while it runs, and own keys are for personal accounts only (orgs run on the operator's choice).

**GitHub auth is a GitHub App, not a login.** `GitHub.Jwt()` signs an RS256 JWT with `openssl`
(`APP_ID`, `APP_KEY` from `.env`); `GitHub.Token(repo)` exchanges it for an installation token,
cached and re-minted with under 10 minutes left, since an implementation outlives the 1h
token. `GitHub.Auth(repo)` turns it into an `env` for one `gh`/`git` call — `GH_TOKEN` plus a
`GIT_CONFIG_*` https auth header. There is no `gh auth login` on the box.

## Invariants — do not soften these

- **The orchestrator ticks checkboxes and commits; the agent never does.** `Texts.Tick()` rewrites one
  byte by offset so task text is never disturbed. `task.md` tells the agent not to commit;
  `--disallowed-tools Bash(git push:*) Bash(gh:*)` enforces it (deny rules beat
  `bypassPermissions`). The agent never publishes. Deny rules match the command *after*
  `PreToolUse` hooks rewrite it, so the server's RTK hook needs the `rtk git push` / `rtk gh`
  forms denied too, and `rtk proxy` (it runs a command raw, unrewritten) — keep all five,
  and add the rewritten form of any new rule.
- **No MCP in any `claude` call: `--strict-mcp-config`, no `--mcp-config`.** Without it
  the target repo's `.mcp.json` spawns its servers on the box, and the claude.ai
  connectors of the account the CLI is logged in with reach every tenant's agent (verified by a spike).
- **What steers the agent is read from base, once per job, never the worktree.** Every
  plan/reply/implement job runs `Steering.Pin()` first: `git fetch origin <base>`, then root
  `CLAUDE.md`, else root `AGENTS.md` (`Steering.Guide()`, `fixtures/guide.json`; the `base` step logs which
  as `guide`) (→ `--append-system-prompt`, over 64 KB fails the job), `.rookery/workflow.json`,
  `.rookery/skills`, `.claude/skills` and `.rookery/agents` (→ a per-job `--plugin-dir` with only `skills/` and
  `agents/`, all `rk:<name>`, removed by `Db.Finish()`, cleared at startup) at that sha, logged as
  the `base` step. `--setting-sources user` keeps the CLI from loading them, or the repo's
  hooks, from the worktree the agent edits. A skill's frontmatter may only carry `name`,
  `description`, `allowed-tools`, `argument-hint`, `disable-model-invocation`; an agent's `name`, `description`, `tools`, `model`,
  `skills`: `hooks:` would run shell on the box. An invalid workflow, a name off `Steering.NamePattern`, or a
  slot naming a skill or agent that is not in the plugin fails the job at start — never a
  silent fallback, since `--agent` ignores an unknown name without an error.
- **Never a `GitHub.Phases` label on a PR, and never `gh issue …` for one.** `Flows.Handle()`'s
  `pr-review` failure path is `gh pr comment`, not `GitHub.Comment()`/`GitHub.SetPhase()`: `gh issue`
  cannot resolve a PR number, and a phase label on a PR would let a later `approve` comment
  run `Implement.Run()` on it. A PR review reads its steering from base like every job, never
  from the PR head.
- **Approval is `Texts.Approves()`, a regex — never an LLM judgement**, matched on `Texts.Unquoted()` (the
  comment minus quoted lines and fenced code, as `Texts.Mention()` reads it), and only from a commenter with
  write, maintain or admin on _that_ repo (`GitHub.CanWrite()`, the collaborator-permission API with
  the repo's installation token; a failed lookup denies). Replies need the same. `Config.Me` (the App's
  bot login) is filtered out so the bot can't approve itself. With `with`, approve and a
  follow-up also need `GitHub.CanWrite()` on every companion (`Flows.Refused()`, after `Steering.Pin()`: a comment,
  phase unchanged); replies need the home only. Never a `GitHub.Phases` label or a comment on a
  companion's issue or PR beyond its own PR body/comments.
- **Caps are checked before every `claude` call** (`Db.CheckCaps()`): `RUN_CAP` calls and
  `USD_CAP` dollars per repo per UTC day (defaults 30 and $20), plus the operator's `PAUSED`
  file in `ROOKERY_HOME`. Every call — failed ones too — is recorded with its
  `total_cost_usd` in `$WORKSPACE/rookery.db`, one SQLite connection per call, so a restart
  keeps the day's count. A cap raises like any other error (comment + `rookery:error`); mid
  implementation that means the current task is committed and the next one never starts.
  Caps are per tenant; `max_tasks` and `max_steps` are per issue — keep them independent.
- **The GitHub token never enters our own environment**, only a per-call `env`: the `claude`
  process inherits it, and the deny rules stop `gh`, not `curl` with a token.
  `GH_TOKEN`/`GITHUB_TOKEN` are popped when `Config` loads for the same reason, and `CLIENT_SECRET`. Every provider's key (`CLAUDE_API_KEY`, `DEEPSEEK_API_KEY`, `ZAI_API_KEY`) is popped too, used or
  not, and kept only in `Config.Keys`; the selected one reaches `claude` only through `Providers.Env()`. An owner's own key
  reaches it the same way and no other; `KEY_SECRET` is popped too. A user's OAuth token lives only inside `Auth.Callback()`: never stored, never in
  the env.
- **`rookery.db` is readable by the agent** (same user, same workspace), so it holds nothing
  replayable: session rows are keyed by the cookie's sha256, and no token is stored. An
  owner's API key is stored only sealed, and is write-only: no response, log line or step ever
  carries it, only its provider, label and last 4 characters.
- **With `RUN_AS` set (the server), every `claude` call runs as that user via `sudo`**
  (DEPLOY.md §5b): it can't read `app.pem`, `.env`, `rookery.db` or the notes, and `sudo`
  drops our env. Worktrees are shared through its group (`Worktrees.Shared()`, umask 002: the unit sets it, `Shell.CheckUmask()` refuses to start without); **the
  clone's `.git` never is** — its hooks and config run when the orchestrator commits, so a
  writable `.git` hands the agent our user back. `Worktrees.Sealed()` keeps each worktree's `.git`
  pointer read-only for the same reason. A new path that runs `claude` goes through
  `Claude.Run()`, and one that reads what it wrote reads as `RUN_AS` (`Notes.Digest()`).
- **The orchestrator writes repo notes; the model never does.** `Notes.Remember()` writes
  `Config.MemoryFile()` from a checked reply (`STATUS` marker, `<notes>` tags, `memory_cap` by a
  rewrite, then a cut), and the memory call has no tools and an empty cwd. A memory job never
  comments or labels: its failure must not look like a failed run. The notes are advisory to the agent
  (`memory-note.md`: code and `CLAUDE.md` win), and any agent on the box can edit any
  repo's file (an accepted limit).
- **The portal never approves.** No approve endpoint, no approve button; `Texts.Approves()` stays a
  regex on issue comments. Visibility comes from the user's own installations; anything
  that steers a repo (cancel, a config PR) needs `GitHub.CanWrite()`. Someone else's run or repo
  is a 404, not a 403. An `/api/admin*` route is a 404 for anyone not in `ADMINS`.
- **The portal writes config only by opening a PR**, never to base or to any branch
  `Steering.Pin()` reads. `Steering.Propose()` refuses any path off `Texts.ConfigFile`, and a change that fails
  `Steering.Steer()` never leaves the box. Merging stays a human's act on GitHub.
- **User-written text is never `innerHTML`** in `ui/portal.html` — issue titles and errors
  go in through `textContent` (`h()`).
- **No path of this box reaches GitHub.** The prompts tell the agent to write about the plan, not where it is
  kept; `Texts.Public()` enforces it on every `gh` input (`GitHub.Gh`: comments, reviews, PR bodies) and
  commit subject: worktree files read from the repo root, plan files are their name alone.
- **The push goes to `https://github.com/<repo>.git`**, not `origin`, so it carries the
  App's token even when the clone's origin is ssh.
- **Planning writes `Plan.Dir()` and nothing else** (`agent-plans/<n>/`, or nothing in the worktree when the plan is outside), enforced by `Plan.Revert()`
  after every `Plan.Run()` call, not by `plan.md`'s wording. It reverts rather than raises,
  so the awaiting-input reply loop can call `Plan.Run()` repeatedly without accumulating stray
  edits. It parses `git status --porcelain -uall` — `-uall` matters, since plain `--porcelain`
  collapses a first-ever `agent-plans/` to one untracked-dir entry that the prefix test would
  then delete.
- **The review is advisory and runs once**, after the task loop and before the push. The
  branch is pushed and the draft PR opened either way, so work is never stranded in a local
  worktree; `changes-needed` only sets `rookery:changes-wanted` — never `rookery:error`, which
  means the run failed. `approve` on it re-runs the checks and the review. Escalating it to a blocking gate or a
  fix loop is specced in the plan doc — a fix loop needs its own bound, because a reviewer
  that appends tasks breaks "every tick strictly reduces the open count". `after` steps keep
  the same shape: checks are advisory, and neither mode appends tasks.
- **`STATUS:` is parsed, never inferred.** `Texts.Marker` requires the marker alone on its line
  (markdown bold around it is tolerated, nothing else); a missing marker is an error, not a guess. A
  reply without one is asked once more for the line alone (`Claude.NoMarker`, same session, under the caps,
  logged as `<key>/status`), and that reply is parsed the same way; the first reply stays the reply.
  The marker is stripped from the text before it is
  posted as a comment.
- **`max_tasks` = 15**, checked every iteration; the loop in `Implement.Run()` is bounded by it
  and throws on non-convergence. Every tick strictly reduces the open count.
- **Never push to base**: `Implement.NotBase()` before `git push`; branch protection on the
  target repo is the backstop, not the primary guard.
- Webhook signature is checked with `CryptographicOperations.FixedTimeEquals()` before anything else; `Webhook.Enqueue()`
  ignores repos absent from `Config.Repos`. Deliveries are deduped on `X-GitHub-Delivery` (last 1000,
  in memory — a restart forgetting them is accepted); the phase-label checks in `Webhook.Enqueue()`
  remain the guard against a redelivery after that.
- **Retention never deletes unpushed commits.** `Repos.DropWorktree()`/`Repos.Offboard()` check
  `Repos.Unpushed()` first and keep everything if it finds any. `Queues.Work()` catches everything
  `Flows.Handle()` lets out, so one bad job cannot kill the loop.
- Every exception in `Flows.Handle()` becomes an issue comment plus `rookery:error` — the loop never
  dies silently.

## Style

.NET's own libraries only, plus `Microsoft.Data.Sqlite`; another package changes what this project
is. Warnings are errors, public members come before private ones. A deliberate failure throws
`RookeryException`; anything else counts as our bug (`Bugs.IsBug()`). `Core/Py.cs` keeps the text
rules (strip, split, format, JSON) that stored rows, prompts and `fixtures/` were written with. Prompts are
`Py.Format()` templates — they are the interface to Claude, so treat their wording
as code. Every text a `claude` call is built from lives in `prompts/<name>.md` (LF, byte for
byte: no trailing newline is added), and the defaults and verdict tables replies are held to in
`prompts/defaults.json` (`Config.Prompt()`, `Config.Defaults`); the local CLI (`cli/`) compiles
them in. GitHub-side texts (comments, PR bodies) stay in the `.cs` file that posts them. `fixtures/*.json` are golden cases (`Texts.Marker`, tasks, `Texts.Unquoted()`, `Steering.Workflow()`,
frontmatter, `Review.Render()`) that the server's and the CLI's tests both run: change a
behaviour there, and both sides must follow. `Shell.Sh()` throws on non-zero; pass `check: false` for the cases (like
`gh label create` on an existing label) where failure is expected.

Phases 1–5 (GitHub App, onboarding
without a restart, approval and caps per repo, parallel repos, portal/API/run log) are
built and deployed (https://rookery.run, see [DEPLOY.md](DEPLOY.md)); phase 6 (more
harnesses) is the GitHub Copilot CLI and OpenCode.

For designing UI pages you must use @DESIGN.md file and follow the rules/patterns there.
