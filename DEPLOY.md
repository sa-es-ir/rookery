# Deploying Rookery to a Linux server

Ubuntu 24.04 LTS. The orchestrator is one .NET 11 service; everything hard is in the two
CLIs it shells out to (`gh`, `claude`). Written against a real deploy — the gotchas at
the bottom each cost an hour, read them before you start.

Replace `OWNER/REPO` and `SERVER_IP` throughout. Each block says which machine and which
user it runs as.

## 0. Before you start

- A **GitHub App** (step 5): permissions Contents RW, Issues RW, Pull requests RW,
  Metadata R — what Rookery uses — plus Actions RW, Checks RW, Discussions RW,
  Workflows RW and Commit statuses R, Claude's own GitHub App's set minus Webhooks
  (unused today: the App asks for Claude's App set, not only what it uses); events Issues + Issue comment + Pull request;
  installed on the target repo. Its App ID,
  private key `.pem` and webhook secret are all the GitHub credentials the box gets —
  no PAT, no `gh auth login`.
- The **target** repo the agent will work on. Never this one.
- **Check the CPU before you pick the server — see [AVX2](#avx2-the-two-hour-one) below.**
  A VPS with a generic `qemu64` CPU model (`/proc/cpuinfo` says `Common KVM processor`)
  cannot run current Claude Code at all, and is stuck on the 4.6 models. On a candidate
  box, before anything else:

  ```bash
  grep -m1 flags /proc/cpuinfo | tr ' ' '\n' | grep -cE '^(avx2|sse4_2)$'   # want 2
  ```

  `0` means ask the provider for `host-passthrough` or pick another server now — it is
  a hypervisor setting, not something to fix after the deploy.

## 1. Packages — server, root

```bash
ssh root@SERVER_IP
apt update && apt install -y gh tmux software-properties-common
add-apt-repository -y ppa:dotnet/backports
apt install -y aspnetcore-runtime-11.0
dotnet --list-runtimes    # Microsoft.AspNetCore.App 11.0.x and Microsoft.NETCore.App 11.0.x
```

Git, curl and openssl ship with 24.04. `gh` from universe (2.45) is new enough for
every call Rookery makes. The runtime is enough here: you build on your own machine (step 3),
which needs the .NET 11 SDK.

Node 22+ is required by the `claude` npm package — 24.04's `npm` pulls Node 18, which
fails in confusing ways:

```bash
curl -fsSL https://deb.nodesource.com/setup_22.x | bash -
apt install -y nodejs
node --version    # v22.x
```

## 2. Service user — server, root

```bash
adduser --disabled-password --gecos "" rookery
mkdir -p /opt/rookery /home/rookery/.claude
```

Run as a normal user, not root: `claude` refuses `--permission-mode bypassPermissions`
under uid 0, which is what Rookery uses.

## 3. Copy the files — your machine

```bash
dotnet run --project server/Rookery.Tests     # the test suite: no network, plain asserts
dotnet publish server/Rookery -c Release -r linux-x64 --self-contained false -o server/Rookery/bin/publish
ssh root@SERVER_IP mkdir -p /opt/rookery/ui
scp -r server/Rookery/bin/publish root@SERVER_IP:/opt/rookery/dotnet
scp -r agents skills docs prompts root@SERVER_IP:/opt/rookery/
scp ui/*.* root@SERVER_IP:/opt/rookery/ui/
scp .env root@SERVER_IP:/opt/rookery/
scp path/to/your-app.private-key.pem root@SERVER_IP:/opt/rookery/app.pem
scp ~/.claude/.credentials.json root@SERVER_IP:/home/rookery/.claude/.credentials.json
```

The binary goes in `/opt/rookery/dotnet`; `ROOKERY_HOME` (step 10) tells it that `.env`, `ui/`,
`prompts/` and the rest are one level up. From Windows, `chmod +x /opt/rookery/dotnet/Rookery`
on the server afterwards.

Skipped on purpose: `work/` (clones are made on the server — step 8),
`ui/tui/` (the server only serves files directly in `ui/`), `.git`.

The credentials copy saves you the interactive login for first light only — the token it
carries rotates, and your laptop refreshing it revokes the server's copy mid-run (see
[the gotcha](#oauth-access-token-has-been-revoked)). Run `claude` → `/login` on the
server once it works, ideally on an account of its own rather than sharing your seat.

## 4. Hand ownership over — server, root

```bash
chown -R rookery:rookery /opt/rookery /home/rookery
chmod 600 /home/rookery/.claude/.credentials.json /opt/rookery/app.pem /opt/rookery/.env
```

`chown` all of `/home/rookery`, not just the two directories — anything root creates
there later (`repos/`, `.ssh/`) otherwise fails with a confusing `Permission denied` on
clone.

Everything from here runs as `rookery`.

## 5. GitHub auth — the App, not a login

GitHub → Settings → Developer settings → **GitHub Apps → New**: webhook URL
`https://HOSTNAME/` (nginx, step 10), content type JSON, a fresh secret; the permissions
and events from step 0. **Callback URL** `https://HOSTNAME/auth/callback` for portal
sign-in (add `http://127.0.0.1:8787/auth/callback` too to test the portal locally).
**Setup URL** (under *Post installation*) `https://HOSTNAME/auth/login` with *Redirect on
update* ticked, and *Request user authorization (OAuth) during installation* **unticked** —
it would send GitHub to the callback without our `state` and the sign-in would fail. After
an install or a repo change the user lands back in the portal with the new list.
Generate a private key and a client secret, then **Install** it on the target repo.

`/opt/rookery/.env` gets these values (the secret replaces any old per-repo one):

```bash
APP_ID=1234567
APP_KEY=/opt/rookery/app.pem
WEBHOOK_SECRET=<the App's webhook secret>
CLIENT_ID=<the App's client id>
CLIENT_SECRET=<the App's client secret>
PUBLIC_URL=https://HOSTNAME
AGENT_USER=rookery-agent   # optional: the handle people @mention on a PR (default rookery-agent)
ADMINS=your-login          # optional: GitHub logins (comma-separated) that may use /admin.html
OWN=your-login,your-org    # optional: owners the /login subscription may run for (default: ADMINS)
KEY_SECRET=<openssl rand -hex 32>   # optional: encrypts owners' own API keys; unset, the Keys page is off
```

Back up `KEY_SECRET` with `.env`. If you lose it or change it, Rookery cannot read any stored
owner key: those owners' jobs fail with "the selected API key cannot be read", and each owner must
add the key again on the portal's Keys page.

With neither `OWN` nor `ADMINS` set, no owner may use the subscription (`claude`): set one before
you deploy, or every job on `claude` fails.

`PUBLIC_URL` being `https://` sets the `Secure` flag on the session cookie.

`/admin.html` is not linked from anywhere. It lists who signed in and sets the provider
(below) for all owners or for one owner. For anyone not in `ADMINS`, its API is a 404.

Per job, Rookery signs a JWT with the key (`openssl`), exchanges it for a one-hour
installation token, and hands that to `gh` and `git` through the environment of that one call — never
its own, so the `claude` process cannot read it. Comments, pushes and PRs all
come from `<slug>[bot]`. `Me` in `server/Rookery/Core/Config.cs` is that login: if your slug is not
`rookery-gha`, change it there before you build.

Do **not** run `gh auth login` on the box. Left logged in, `~/.config/gh/hosts.yml` is a
long-lived personal token the agent could read; `gh auth status` should say
"not logged in". Who may approve is not configured here: anyone with write, maintain or
admin on the issue's repo can, looked up per comment.

Without step 5b the agent runs as the same user that can read `app.pem`, and the key
outranks any token minted from it: the deny rules stop `gh` and `git push`, not
`openssl` + `curl`, and with Workflows RW the key can also push CI that reads a repo's
secrets. Do step 5b.

## 5b. A second user for the agent — server, root

`claude` runs as `rookery-run`, which can't read `app.pem`, `.env`, `rookery.db`, the notes
or `rookery`'s home. The orchestrator starts every call with `sudo -u rookery-run` when
`RUN_AS` is set; unset, everything runs as `rookery` as before.

```bash
adduser --disabled-password --gecos "" rookery-run
usermod -aG rookery-run rookery          # we read its transcripts and share the worktrees
cat > /etc/sudoers.d/rookery-run <<'EOF'
Defaults:rookery !use_pty, !lecture
Defaults:rookery env_keep += "ANTHROPIC_BASE_URL ANTHROPIC_API_KEY ANTHROPIC_DEFAULT_OPUS_MODEL ANTHROPIC_DEFAULT_SONNET_MODEL ANTHROPIC_DEFAULT_HAIKU_MODEL COPILOT_PROVIDER_TYPE COPILOT_PROVIDER_BASE_URL COPILOT_PROVIDER_API_KEY COPILOT_MODEL"
rookery ALL=(rookery-run) NOPASSWD: ALL
EOF
chmod 440 /etc/sudoers.d/rookery-run && visudo -cf /etc/sudoers.d/rookery-run
```

`!use_pty` is load-bearing: with a pty sudo moves the command into a new session, and
cancel (`pkill -s` on the job's session) would miss it.

The `env_keep` line lets a non-Claude `PROVIDER` (below) reach the agent. sudo keeps those
variables only when the orchestrator sets them, so with `PROVIDER=claude` it changes nothing.
The `COPILOT_*` names are for the second harness (below).

Then step 7 (CLI, `/login`, RTK) **as `rookery-run`**, not `rookery`, plus
`git config --global safe.directory '*'` (the worktrees are `rookery`'s). On a box that
already ran as `rookery`: move `~/.claude/.credentials.json` across rather than copy it
(two copies revoke each other on refresh), and copy `~/.claude.json` and
`~/.claude/projects/` so in-flight sessions resume. Then:

```bash
W=/opt/rookery/work
mkdir -p $W/repos $W/memory && chown rookery:rookery $W/repos $W/memory
chmod 700 $W/memory; chmod 600 $W/rookery.db $W/memory/* 2>/dev/null
for d in $W/*_*; do    # existing worktree roots; new ones are set up by Rookery
  chgrp -R rookery-run "$d"; chmod -R g+rwX "$d"; find "$d" -type d -exec chmod g+s {} +
  find "$d" -mindepth 2 -maxdepth 2 -name .git -type f -exec chmod 644 {} +
done
echo RUN_AS=rookery-run >> /opt/rookery/.env && systemctl restart rookery
```

What it rests on: the worktrees are shared through the `rookery-run` group (both sides
`umask 002`), but each clone's `.git` is not — the agent can read it, never write it. Its
config and hooks run when the orchestrator commits, so a writable `.git` would hand the
agent `rookery` again. The same goes for a worktree's `.git` pointer file (mode 644). A
side effect: the agent can't `git add`, `stash` or commit at all, which the TASK prompt
asked of it anyway. Check it:

```bash
sudo -u rookery sudo -n -u rookery-run cat /opt/rookery/app.pem   # Permission denied
grep Groups /proc/$(systemctl show -p MainPID --value rookery)/status   # includes rookery-run's gid
```

Known ceilings: every tenant's worktrees are still one user's (the sandbox fixes that), and
a directory the agent creates without group write (an explicit `mkdir -m 700`) blocks its
removal when the PR closes — it logs and the directory stays.

### Another model provider — optional

By default every `claude` call uses the CLI's own `/login`. To send them to DeepSeek
instead, add to `/opt/rookery/.env` and restart:

```bash
PROVIDER=deepseek
DEEPSEEK_API_KEY=sk-...
```

For Claude by API key (Anthropic's API, billed per token, not the subscription):

```bash
PROVIDER=anthropic
CLAUDE_API_KEY=sk-ant-...
```

Use `CLAUDE_API_KEY`, not `ANTHROPIC_API_KEY`: Rookery removes that one at startup.

For GLM (Z.ai, pay-as-you-go API only, never the Coding Plan):

```bash
PROVIDER=glm
ZAI_API_KEY=...
```

Before you do this, tell the tenants: their code goes to DeepSeek or Z.ai. With
`RUN_AS` set, the sudoers file needs the `env_keep` line from §5b. Without it, the CLI
uses `rookery-run`'s `/login`, and the first call fails with `no <provider> price for model
claude-…`. An unknown `PROVIDER`, or no key for it, stops the service at startup.

To switch back, set `PROVIDER=claude` (or delete the line) and restart. Sessions resume
across the switch in both directions, so issues that are in progress continue.

`PROVIDER` is only the default. `/admin.html` can change the default, or set a provider for
one owner, with no restart; it applies from the next `claude` call. It offers a provider
only if its key is in `.env`, so put in every key you want to select (`PROVIDER` can stay
`claude`). If you remove a key that a stored setting uses, the startup log names the
setting, and that owner's jobs fail until you put the key back or change the setting.

The `/login` subscription (`claude`) runs only the owners in `OWN`. Any other owner needs an
override on `/admin.html` to a provider with a key (`anthropic`, `deepseek` or `glm`), or a key of
its own selected on the portal's Keys page (personal accounts only). With neither, its jobs fail
with "no API key for <owner>" and a link to the Keys page. Not even the stored default runs an
owner outside `OWN`. The admin page does not offer `claude` for those
owners, and the startup log names each old `claude` override for one of them. Before you
deploy this, check the Owners table and set an override for every owner that must keep running.

### GitHub Copilot CLI as the harness — optional

The agent can run on the GitHub Copilot CLI in place of Claude Code, on the same provider and
key (`anthropic`, `deepseek`, `glm`; an owner's own key too). It needs no GitHub login and no
Copilot plan. Install it **as `rookery-run`** (the user that runs the agent), pinned to the
version the isolation was tested on:

```bash
npm install -g --prefix ~/.local @github/copilot@1.0.129
~/.local/bin/copilot --version
```

The sudoers `env_keep` line needs the four `COPILOT_*` names from §5b. Then select it on
`/admin.html`: "Default harness", or the Harness column for one owner. It applies from the next
job, with no restart. A plan conversation stays on the harness that it started on. The `claude`
provider (the `/login` subscription) always runs on Claude Code.

Do not run `copilot` for Rookery with your own home, and do not trust a folder in it: each repo
has its own `COPILOT_HOME` at `$WORKSPACE/copilot/<owner>_<repo>`, and Rookery empties it, except
the sessions, before each call. The RTK hook does not run on Copilot, since its hooks are off.
Before you change the version, test on your machine that nothing in a repo steers the agent
(hooks, MCP servers, skills, commands and agent files) and that the deny rules hold. It needs no key:

```bash
dotnet run --project server/Rookery.Tests -- copilot        # the copilot on your PATH
docker run --rm -e COPILOT=1.0.129 -v "${PWD}:/src:ro" mcr.microsoft.com/dotnet/sdk:11.0 sh /src/server/Rookery.Tests/run-as.sh   # Linux, both users
```

### OpenCode as the harness — optional

The agent can also run on OpenCode, on the same providers and keys. It needs no OpenCode
account. Install it **as `rookery-run`**, pinned to the version the isolation was tested on:

```bash
npm install -g --prefix ~/.local @opencode/cli@2.6.7
~/.local/bin/opencode --version
```

The sudoers file needs no change: the call uses `ANTHROPIC_BASE_URL` and `ANTHROPIC_API_KEY`,
which §5b keeps. Select it on `/admin.html`, as you select Copilot. An owner of a personal
account that runs on its own key can also choose a harness on the portal's Keys page. That
choice wins over the admin page for as long as the key is selected.

Each repo has its own OpenCode home at `$WORKSPACE/opencode/<owner>_<repo>`. Rookery empties it,
except the sessions, before each call. If you remove a CLI that an owner's setting uses, the
startup log names it, and the jobs of that owner fail until you install it again or change the
setting. The RTK hook does not run on OpenCode.

Before you change the version, run the same test for it. It needs no key:

```bash
dotnet run --project server/Rookery.Tests -- opencode        # the opencode on your PATH
docker run --rm -e OPENCODE=2.6.7 -v "${PWD}:/src:ro" mcr.microsoft.com/dotnet/sdk:11.0 sh /src/server/Rookery.Tests/run-as.sh   # Linux, both users
```

## 6. Git identity — server, rookery

```bash
git config --global user.name  "rookery-agent"
git config --global user.email "you@example.com"
```

Not optional. The orchestrator commits after every task and git refuses without an
identity — you would only find out fifteen minutes into a run.

## 7. Claude CLI — server, rookery

```bash
npm install -g --prefix ~/.local @anthropic-ai/claude-code@2.1.110
echo 'export PATH="$HOME/.local/bin:$PATH"' >> ~/.bashrc
source ~/.bashrc
which claude && claude --version
```

**The version pin is load-bearing on CPUs without AVX2** — see the gotcha below. On a
modern CPU, drop the pin; keep `--prefix ~/.local` either way, so no root is needed.

Gate before going further:

```bash
timeout 120 claude -p 'say ok' --output-format json </dev/null
```

JSON with a `"result"` field means the whole chain works — this is the exact call
Rookery makes. If it asks for auth, run plain `claude` once, finish the prompts,
`/exit`. That writes `~/.claude.json`, the onboarding flag the credentials file does not
cover.

### RTK — optional, server, root then rookery

[RTK](https://github.com/rtk-ai/rtk) is a `PreToolUse` hook that compacts command output
(`git status`, `ls`, test runners) before the agent reads it. `--setting-sources user` still
loads the `rookery` user's own settings, so one hook covers every tenant. The musl build runs
on the no-AVX2 CPU.

```bash
# root: a binary the agent can't replace
v=v0.50.0; cd "$(mktemp -d)"
curl -fsSLO https://github.com/rtk-ai/rtk/releases/download/$v/rtk-x86_64-unknown-linux-musl.tar.gz
curl -fsSLO https://github.com/rtk-ai/rtk/releases/download/$v/checksums.txt
sha256sum -c --ignore-missing checksums.txt && tar xzf rtk-*.tar.gz
install -o root -g root -m 755 rtk /usr/local/bin/rtk

# rookery: never pass publishing commands through the hook; telemetry stays off (the default)
rtk config --create
sed -i 's/^exclude_commands = \[\]/exclude_commands = ["git push", "gh"]/' ~/.config/rtk/config.toml
cat > ~/.claude/settings.json <<'EOF'
{ "hooks": { "PreToolUse": [ { "matcher": "Bash",
    "hooks": [ { "type": "command", "command": "/usr/local/bin/rtk hook claude" } ] } ] } }
EOF
```

**Don't use `rtk init -g`.** It also writes instructions into `~/.claude/CLAUDE.md`, which
every tenant's agent would load. The hook is enough.

**The exclusions are only one of two guards.** Deny rules match the command after the hook
rewrites it. Without the exclusions, `git push` becomes `rtk git push` and *runs* (spike,
2 October 2026). Rookery also denies `rtk git push` / `rtk gh`, so a config reset doesn't
reopen the hole. Keep both.

`rtk gain` shows the savings. To remove it: delete `~/.claude/settings.json`.

## 8. Target repos — GitHub, not the server

There is no repo list to write. At startup Rookery asks the App for every repository it
is installed on, clones each one over https into `$WORKSPACE/repos/<owner>_<repo>`
(`WORKSPACE` defaults to `/opt/rookery/work`), creates the `rookery:*` labels, and takes
the base branch from the repo's `default_branch`. After that, `installation` and
`installation_repositories` events keep the list current — no restart:

- **Add a repo** — App settings → *Install App* → the gear on your account →
  *Repository access*. With *Only select repositories*, pick it there; with
  *All repositories*, a new repo is added the moment it is created. The journal shows
  `OWNER/REPO live, base main`.
- **Remove a repo** — deselect it (or uninstall the App). Rookery stops accepting its
  events at once, then deletes the clone and every worktree — unless a worktree branch has
  commits that are not on GitHub, in which case it logs `NOT removed — unpushed commits`
  and keeps everything. Push or delete that branch by hand, then remove the directories.
- **A PR closes** (merged or not) — the issue's worktree is removed, with the same
  unpushed-commits check.

A repo with no commits yet has no base to branch from: give it a first commit (a README)
before triggering an issue there.

For one-off `gh` calls as the App (there is no `gh` login on the box):

```bash
tok() (    # a subshell: APP_ID and APP_KEY stay in it
  cd /opt/rookery && eval "$(grep -E '^APP_(ID|KEY)=' .env)"
  b64() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }
  field() { node -p "JSON.parse(require('fs').readFileSync(0)).$1"; }
  api() { curl -fsS -H "Authorization: Bearer $jwt" "$@"; }
  now=$(date +%s)
  jwt=$(printf '{"alg":"RS256"}' | b64).$(printf '{"iat":%d,"exp":%d,"iss":"%s"}' $((now-60)) $((now+540)) "$APP_ID" | b64)
  jwt=$jwt.$(printf %s "$jwt" | openssl dgst -sha256 -sign "$APP_KEY" -binary | b64)
  id=$(api "https://api.github.com/repos/$1/installation" | field id)
  api -X POST "https://api.github.com/app/installations/$id/access_tokens" | field token
)
GH_TOKEN=$(tok OWNER/REPO) gh issue list --repo OWNER/REPO
```

Check `/opt/rookery/.env`: note `WEBHOOK_SECRET` for step 10. Optional: `RUN_CAP` (default
30 `claude` calls) and `USD_CAP` (default 20) per repo per UTC day. Usage is in
`$WORKSPACE/rookery.db`; the portal shows it, or (`apt install sqlite3`):

```bash
sqlite3 /opt/rookery/work/rookery.db "SELECT COUNT(*), SUM(usd) FROM runs WHERE repo = 'OWNER/REPO' AND day = date('now')"   # today
touch /opt/rookery/PAUSED     # stop every new claude call, all repos; rm it to resume
```

## 9. Test before any webhook — server, rookery

```bash
cd /opt/rookery
export ROOKERY_HOME=/opt/rookery
umask 002                                    # needed with RUN_AS (§5b); the unit sets it in step 10
dotnet/Rookery OWNER/REPO 12                 # plan issue 12 -> posts a comment, sets rookery:awaiting-approval
dotnet/Rookery OWNER/REPO 12 approve         # task loop -> push -> draft PR
```

Same code path as the webhook; only the transport differs. If these pass, the agent is
deployed and only delivery is left.

## 10. Listen — server, root

Rookery binds `127.0.0.1:8787` by default and stays there: nginx fronts it
with TLS. Leave `HOST` unset — `HOST=` (empty) binds all interfaces
and exposes plain HTTP on 8787.

Run it under systemd from the start — the unit file and `systemctl` need **root**, the
process itself runs as `rookery` via `User=`:

```bash
tee /etc/systemd/system/rookery.service >/dev/null <<'EOF'
[Service]
User=rookery
WorkingDirectory=/opt/rookery
ExecStart=/opt/rookery/dotnet/Rookery
Restart=always
# RUN_AS shares the worktrees through a group; Rookery refuses to start without this
UMask=0002
# an agent process killed for memory fails its own call, not the whole orchestrator
OOMPolicy=continue
Environment=ROOKERY_HOME=/opt/rookery
Environment=PATH=/home/rookery/.local/bin:/usr/local/bin:/usr/bin:/bin

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable --now rookery
journalctl -u rookery -n 20 --no-pager     # want: listening on 127.0.0.1:8787 for OWNER/REPO ... UI at https://HOSTNAME/
```

Every later change to the code or `.env` needs both halves — copy it up, then restart,
as **root** (`rookery` is not a sudoer):

```bash
dotnet publish server/Rookery -c Release -r linux-x64 --self-contained false -o server/Rookery/bin/publish   # your machine
scp -r server/Rookery/bin/publish root@SERVER_IP:/opt/rookery/dotnet.new   # your machine
scp -r agents skills docs prompts root@SERVER_IP:/opt/rookery/           # your machine, when they changed
scp ui/*.* root@SERVER_IP:/opt/rookery/ui/                               # likewise
cd /opt/rookery && chmod +x dotnet.new/Rookery                           # server, root, from here on
chown -R rookery:rookery dotnet.new agents skills docs prompts ui
rm -rf dotnet.old && mv dotnet dotnet.old && mv dotnet.new dotnet
systemctl restart rookery                                                # back: swap dotnet.old in again
```

Copying alone changes nothing — the running process keeps the old code, and `.env` is read
once at startup. A restart stops the running jobs, so check the portal first. (The repo list is rebuilt from the
App at every start and kept current by events after that.)

Kill any foreground `dotnet/Rookery` or `tmux` session first, or the unit dies on
`Address already in use`. `systemctl is-active rookery` and a `pid=` in
`ss -lntp | grep 8787` matching `systemctl show -p MainPID rookery` tell the unit apart
from a leftover manual run — a port probe cannot, both answer identically.

`User=` makes systemd set `HOME=/home/rookery` itself, so `claude` finds
`~/.claude/.credentials.json`. The explicit `PATH` is the only environment you must
supply: systemd does not read `.bashrc`, and without `~/.local/bin` first it would find
the system `claude`.

### nginx and TLS — server, root

DNS first: an A record `HOSTNAME` → `SERVER_IP`. certbot needs it to resolve.

```bash
apt install -y nginx
rm /etc/nginx/sites-enabled/default
tee /etc/nginx/sites-available/rookery >/dev/null <<'EOF'
server {
    listen 80 default_server;
    listen [::]:80 default_server;
    server_name HOSTNAME;

    client_max_body_size 26m;           # GitHub webhooks go up to 25 MB; nginx's default is 1 MB

    location / {
        proxy_pass http://127.0.0.1:8787;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    }
}
EOF
ln -s /etc/nginx/sites-available/rookery /etc/nginx/sites-enabled/
nginx -t && systemctl reload nginx
apt install -y certbot python3-certbot-nginx
certbot --nginx -d HOSTNAME          # adds the 443 server and the http -> https redirect
```

The portal's session cookie and the OAuth code cross this hop, so never serve it over
plain http on a public host. `PUBLIC_URL=https://HOSTNAME` turns on the `Secure` cookie flag.

### Prove it is reachable before touching GitHub

From your own machine. In PowerShell use `curl.exe` — bare `curl` is `Invoke-WebRequest`:

```bash
curl.exe -s -o NUL -w "%{http_code}\n" https://HOSTNAME/                    # 200, landing page
curl.exe -s -o NUL -w "%{http_code}\n" https://HOSTNAME/portal.html         # 200
curl.exe -s -o NUL -w "%{http_code}\n" -X POST -d '{}' https://HOSTNAME/    # 401 = HMAC rejected it: correct
curl.exe -s -m 5 http://SERVER_IP:8787/                                     # must fail: 8787 is loopback only
curl.exe -s -o NUL -w "%{http_code}\n" https://HOSTNAME/healthz             # 200 ok — use for uptime monitors
```

| Result | Meaning |
|---|---|
| `401` on the POST | **Working.** The HMAC rejected an unsigned body — exactly right. |
| `502` | nginx is up, the app is not (down, or still reading its repos at startup). |

## 11. Deliver — GitHub

Nothing per repo: the App's own webhook (step 5) delivers every installed repo's events.
**Delete any old per-repo webhook** pointing at the same URL — its secret no longer
matches, so it only adds red `401`s.

App settings → **Advanced → Recent Deliveries** should show green `204`s (a `ping`
redelivered after the restart is a quick check); a red `401` means the App's secret does
not match `WEBHOOK_SECRET` in `.env`. If a CDN or WAF sits in front, make sure its bot
protection does not block GitHub's deliveries.

Portal: `https://HOSTNAME/` → *Open portal* → *Sign in with GitHub* → back on
`/portal.html` with your repos listed.

Now label a **fresh** issue `rookery:trigger` — Rookery ignores any issue that already
carries a `rookery:*` phase label, so the issues you exercised by CLI in step 9 will not
re-fire (see the gotchas). `job: start` in `journalctl -u rookery -f` means the chain is
live end to end.

---

## Gotchas

### AVX2 (the two-hour one)

Claude Code **≥ 2.1.113** ships a Bun/JavaScriptCore binary (215–240MB) (`bin/claude.exe`, an
ELF despite the name) that assumes a modern x86-64 baseline. On a VPS whose CPU model is
a generic `qemu64`, it does not fail — it **spins at 100% CPU forever**.
`claude --version` answers instantly because it exits before JIT warmup, while
`claude --help` and `claude -p` hang with no output, no network traffic, and no error.
Rookery captures stdout, so the symptom is a run parked at
`claude plan — this takes a while...` indefinitely.

Diagnose in ten seconds:

```bash
grep -m1 flags /proc/cpuinfo | tr ' ' '\n' | grep -cE '^(avx2|sse4_2)$'   # 0 = broken
claude --help >/dev/null 2>&1 & sleep 5; ps -o pcpu,comm -p $!; kill $!   # ~100% = spinning
```

Fixes, best first:

1. Ask the host to set the VM's CPU model to `host-passthrough`. This is hypervisor-side;
   you cannot change it from inside the guest.
2. Move to a provider that exposes AVX2 (Hetzner, Vultr, DigitalOcean, Scaleway).
3. Pin **2.1.110** (2.1.112 is the last release with `bin: cli.js`, which runs on Node's
   V8 and does not care; `2.1.113` is the first with the binary — checked with
   `npm view @anthropic-ai/claude-code@<v> bin`).

With (3), a bare `npm install -g @anthropic-ai/claude-code` silently reinstalls the broken
build and puts you right back here. Keep the pin. (Without `--prefix ~/.local` it fails
anyway: npm's default prefix is `/usr`, which `rookery` cannot write.)

**(3) costs you the current models.** The pinned CLI resolves `opus`/`sonnet` to
`claude-opus-4-6`/`claude-sonnet-4-6`. A full id on the command line
(`--model claude-sonnet-5-5`) works on it, but a full id in an agent's `model:`
frontmatter is silently ignored — the call falls back to the default model — so the
`planmaker`/`reviewer` roles cannot be moved to a newer model without code changes.
Only (1) or (2) gets you the latest CLI and models with no code change.

Rolling back after a bad upgrade — no service restart needed, each call spawns a fresh
`claude`:

```bash
npm install -g --prefix ~/.local @anthropic-ai/claude-code@2.1.110   # server, rookery
timeout 90 claude -p 'reply with ok' --output-format json </dev/null
```

### The bot ignores my comments

You comment, GitHub's **Recent Deliveries** shows a green `204`, and nothing happens — no
reply, no phase flicker, and `journalctl -u rookery | grep 'job:'` shows no `job: continue`.

The 204 means nothing: the server answers *before* it reads the event, so that a slow job
never trips GitHub's 10s delivery timeout. Every authenticated payload reports green
whether it was acted on or dropped.

Rookery drops an `issue_comment` unless all three hold — check them in this order:

```bash
journalctl -u rookery --no-pager | grep 'listening on'   # "(bot user: ...)" must be the App's, not you
journalctl -u rookery --no-pager | grep 'permission lookup'   # a failed write-access check denies
GH_TOKEN=$(tok OWNER/REPO) gh api repos/OWNER/REPO/collaborators/YOU/permission -q .permission  # admin or write
GH_TOKEN=$(tok OWNER/REPO) gh issue view N --repo OWNER/REPO --json labels   # some rookery:* phase label
```

Then the App itself: its **Issue comment** event must be ticked (App settings →
Permissions & events). With only **Issues**, a label still fires `job: start`, which
makes the agent look alive while every comment is silently lost. **Pull request** must be
ticked too: without it `rookery:pr-review` and review requests do nothing, and a closed PR
never frees its worktree. (A `@rookery-agent` mention on a PR arrives as Issue comment.)

Do not "fix" this by dropping the bot-login check (`Config.Me`). The bot comments after every planning round;
without the filter its own comment comes back as a reply and loops forever, and it can
approve itself.

### "I approve it" is not an approval

The approval regex is `^\s*(approve|approved|lgtm|go ahead)\b`, so the
comment must **begin** with one of those words. `approve` and `Approve, ship it` work;
`I approve it` does not, and neither does `approves it` — the `\b` requires the word to
end there.

It does not fail loudly, which is the confusing part. On `rookery:awaiting-approval` a
non-matching comment is fed back as developer feedback —
another planning round, another comment, no implementation. It looks like the agent
ignored you when it actually re-planned.

### `OAuth access token has been revoked`

Mid-run, `claude failed (1)` with `api_error_status: 401` and
`"OAuth access token has been revoked."` (or `"… has expired."`, when the box ran on another provider long enough for the token to lapse) — the `.credentials.json` copied in step 3 is a
snapshot of a **rotating** token. Your laptop refreshing it, or any re-login on that
account, revokes the server's copy. Permanent, not transient, and it recurs.

Log the server in on its own instead:

```bash
su - rookery-run    # the RUN_AS user (§5b) runs claude; `rookery` only without RUN_AS
claude            # /login — prints a URL, authorize it in a browser, paste the code back
timeout 120 claude -p 'say ok' --output-format json </dev/null    # the step 7 gate again
```

Then comment `approve` on the issue: it is on `rookery:error` with every task before the
failing one already committed, so the loop resumes at the first unticked box.

The credentials copy is a convenience for first light. If the revocation keeps recurring,
two machines are contending for one seat — give the bot its own account.

### Hangs are silent by design

A `claude` call has no timeout, so one that spins blocks its repo's queue with nothing in the
journal after `this takes a while...`. Its stdin is closed, so a prompt fails at once and never
waits. Cancel the run in the portal: the process is killed and the issue gets a comment and
`rookery:error`.

### Debugging a hang, in order

```bash
timeout 60 claude --debug --verbose -p 'say ok'    # NO pipe — `| tail` buffers everything until exit
timeout 30 claude -p 'say ok' </dev/null; echo $?  # instant error = waiting on a prompt; 124 = blocked elsewhere
curl -sS -o /dev/null -w '%{http_code} %{time_total}\n' https://api.anthropic.com/v1/messages
node -e "fetch('https://api.anthropic.com/v1/messages',{method:'POST',body:'{}'}).then(r=>console.log(r.status))"
strace -f -tt -o /tmp/cl.trace claude --help       # no connect() and no blocked read = userspace spin
```

A `405` from that curl in under a second means the network and the endpoint are fine.
Anthropic does not serve sanctioned regions, so `curl https://ipinfo.io/json` is worth one
look — but a geo-block is a fast 403, never a hang.

### Smaller ones

- `git fetch` prompting for a username, or `Repository not found` on a private repo, means
  the clone's origin is ssh or the App is not installed on that repo.
- A repo that left the installation while the service was down keeps its clone: removal
  is event-driven only. Delete `$WORKSPACE/repos/<owner>_<repo>` and
  `$WORKSPACE/<owner>_<repo>` by hand.
- `sign failed` / `Could not open file` from `openssl` at the first job: `APP_KEY` points at
  a missing or unreadable `.pem` — it must be owned by `rookery`.
- With NodeSource Node, the npm package installs under `/usr/lib/node_modules`, not
  `/usr/local/lib/node_modules` — deleting the wrong tree looks like a failed reinstall.
- A phase label left over from a crashed run blocks re-triggering:
  `gh issue edit N --repo OWNER/REPO --remove-label rookery:planning`.
- Re-commenting `approve` after a failure resumes at the first unticked task; everything
  finished before it is already committed.
- A restart is deaf for the few seconds the startup takes: a comment in that window gets a
  `502` in Recent Deliveries and GitHub does not retry it. Hit **Redeliver** — dedupe on
  `X-GitHub-Delivery` only drops ids the server actually received.
- `hit its daily cap` as the error comment: the repo used `RUN_CAP` claude calls or
  `USD_CAP` dollars today (UTC). Wait for 00:00 UTC or raise the cap in `.env` and restart,
  then comment `approve` again.
