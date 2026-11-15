//! `rookery`: Rookery's flow — plan, approve, a fresh claude session per task, the orchestrator
//! ticks and commits, an advisory review — on a local git repo. No GitHub, no server.
mod approve;
mod cancel;
mod claude;
mod config;
mod input;
mod items;
mod live;
mod logo;
mod memory;
mod plan;
mod review;
mod steer;
mod text;

use clap::{CommandFactory, Parser, Subcommand};
use serde_json::json;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::ExitCode;
use steer::{git_text, steer};

/// the oldest claude this was checked against: the server's pinned version
const MIN_CLAUDE: [u64; 3] = [2, 1, 110];

#[derive(Parser)]
#[command(name = "rookery", version, about = "Plan, approve, and let Claude Code implement it task by task, in a local git repo.",
          long_about = "Plan, approve, and let Claude Code implement it task by task, in a local git repo.\n\nRun `rookery` with no command to type commands at a prompt.")]
struct Cli {
    #[command(subcommand)]
    cmd: Option<Cmd>,
}

#[derive(Subcommand)]
enum Cmd {
    /// Describe a change; rookery plans it in its own worktree and asks, or shows the tasks
    New {
        /// What to change, in a few words (the rest of the line; no quotes needed)
        #[arg(required = true, num_args = 1..)]
        title: Vec<String>,
        /// More detail: the issue's body
        #[arg(short = 'm', long = "message", conflicts_with = "file")]
        body: Option<String>,
        /// Read the body from a markdown file
        #[arg(short = 'f', long)]
        file: Option<PathBuf>,
        /// The branch to start from and read CLAUDE.md and .rookery/ from [default: the checked-out branch]
        #[arg(long)]
        base: Option<String>,
        /// Let the agent use your own MCP servers (never the repo's .mcp.json)
        #[arg(long)]
        mcp: bool,
    },
    /// Answer an item's questions, or change its plan; rookery plans again in the same session
    Reply {
        /// The item's number
        n: u64,
        /// Your answer (the rest of the line; no quotes needed). Left out: pick from the planner's options
        #[arg(num_args = 0..)]
        text: Vec<String>,
        /// Let the agent use your own MCP servers (never the repo's .mcp.json)
        #[arg(long)]
        mcp: bool,
    },
    /// Run an item's tasks, one fresh session each, then its after steps and the review; nothing is pushed
    Approve {
        /// The item's number
        n: u64,
        /// Stop before a call once the run has spent this many dollars [default: max_usd in ~/.rookery/config.json, else no cap]
        #[arg(long)]
        max_usd: Option<f64>,
        /// Let the agent use your own MCP servers (never the repo's .mcp.json)
        #[arg(long)]
        mcp: bool,
    },
    /// Ask about an implemented item, or ask for a change: an answer changes nothing, a change is committed and reviewed again
    Ask {
        /// The item's number
        n: u64,
        /// Your question or the change you want (the rest of the line; no quotes needed)
        #[arg(required = true, num_args = 1..)]
        note: Vec<String>,
        /// Stop before a call once the run has spent this many dollars [default: max_usd in ~/.rookery/config.json, else no cap]
        #[arg(long)]
        max_usd: Option<f64>,
        /// Let the agent use your own MCP servers (never the repo's .mcp.json)
        #[arg(long)]
        mcp: bool,
    },
    /// Review the commits on a branch since it left its base: advisory, read-only, nothing to approve
    Review {
        /// <base>..<ref>, <base>...<ref> or <ref>: both forms mean the commits on <ref> since it
        /// left <base> [default: the checked-out branch, since the base branch it forked from:
        /// origin's default, main, master, develop, dev or trunk, whichever it left last]
        range: Option<String>,
        /// A question for the reviewer; it also reviews again a change it already reviewed
        #[arg(short = 'm', long)]
        note: Option<String>,
        /// Let the agent use your own MCP servers (never the repo's .mcp.json)
        #[arg(long)]
        mcp: bool,
    },
    /// Show an item: its phase, branch, commits, tasks and the review
    Show {
        /// The item's number
        n: u64,
    },
    /// List this repo's items: number, phase, tasks done and title
    Ls,
    /// The last runs, one line each; with an item's number, every run of it and its steps
    Log {
        /// The item's number
        n: Option<u64>,
    },
    /// Remove an item's worktree and branch; refused while they hold work that is nowhere else
    Drop {
        /// The item's number
        n: u64,
        /// Drop it even with uncommitted changes, or commits on no other branch and no remote
        #[arg(long)]
        force: bool,
    },
    /// Show the notes rookery keeps about this repo for its agents, or forget them
    Memory {
        /// Delete the notes; the next run starts new ones
        #[arg(long)]
        clear: bool,
    },
    /// Pick the provider every claude call runs on (your Claude login, or an API key), and add its key
    Config {
        /// claude, anthropic, deepseek or glm [default: choose from a list]
        provider: Option<String>,
        /// Remove this provider's saved key (calls go back to your Claude login if it was in use)
        #[arg(long)]
        forget: bool,
    },
    /// Check git, claude and this repo's steering, then make one small claude call (about $0.01)
    Doctor {
        /// The branch to read CLAUDE.md and .rookery/ from [default: the checked-out branch]
        #[arg(long)]
        base: Option<String>,
    },
}

/// The repo rookery runs in. Its state lives in the git common dir, so it is never committed,
/// every worktree shares it, and it goes when the repo goes.
#[derive(Clone)]
pub struct Repo {
    pub root: PathBuf,
    pub state: PathBuf,
    pub key: String,
}

pub fn repo(dir: &Path) -> Result<Repo, String> {
    // git says C:/x on Windows, and a join there adds \: native separators, so paths read as one
    let native = |s: String| PathBuf::from(if cfg!(windows) { s.replace('/', "\\") } else { s });
    let root = native(git_text(dir, &["rev-parse", "--show-toplevel"]).map_err(|_| "this is not a git repo".to_string())?);
    let common = native(git_text(dir, &["rev-parse", "--path-format=absolute", "--git-common-dir"])?);
    let key = claude::sid(&root.to_string_lossy())[..8].to_string();
    Ok(Repo { state: common.join("rookery"), root, key })
}

/// `--base`, else the checked-out branch -> (branch, its commit).
pub fn base_of(root: &Path, base: Option<String>) -> Result<(String, String), String> {
    let base = match base {
        Some(b) => b,
        None => match git_text(root, &["rev-parse", "--abbrev-ref", "HEAD"])? {
            b if b == "HEAD" => return Err("HEAD is detached: name the base branch with --base".into()),
            b => b,
        },
    };
    let sha = git_text(root, &["rev-parse", "--verify", "--quiet", &format!("{base}^{{commit}}")])
        .map_err(|_| format!("{base} is not a branch or commit here"))?;
    Ok((base, sha))
}

fn version(s: &str) -> Option<[u64; 3]> {
    let mut it = s.split_whitespace().next()?.split('.').map(|x| x.parse().ok());
    Some([it.next()??, it.next()??, it.next()??])
}

/// `git --version`, or what to install.
fn git_check() -> Result<String, String> {
    git_text(Path::new("."), &["--version"]).map_err(|_| "git is not on PATH. Install it first: https://git-scm.com/downloads".into())
}

/// The claude on PATH and its version, or what to install or update.
fn claude_check() -> Result<String, String> {
    let b = claude::bin()?;
    let dotted = |v: [u64; 3]| v.map(|x| x.to_string()).join(".");
    let v = std::process::Command::new(&b).arg("--version").output().map(|o| String::from_utf8_lossy(&o.stdout).trim().to_string());
    match v.as_deref().ok().and_then(version) {
        Some(v) if v >= MIN_CLAUDE => Ok(format!("{} {}", b.display(), dotted(v))),
        Some(v) => Err(format!("{} is {}; rookery needs {} or later (`claude update`)", b.display(), dotted(v), dotted(MIN_CLAUDE))),
        None => Err(format!("{} --version did not answer: {v:?}", b.display())),
    }
}

/// A missing or old git or claude, as a hint before a command starts; the command still runs.
/// `claude` is false for the commands that never call it (ls, show, config …).
fn preflight(claude: bool) {
    let mut bad = vec![git_check().err()];
    if claude {
        bad.push(claude_check().err());
    }
    for e in bad.into_iter().flatten() {
        eprintln!("rookery: {e}");
    }
}

/// Colour on a terminal, unless NO_COLOR is set.
pub fn colour() -> bool {
    use std::io::IsTerminal;
    std::io::stdout().is_terminal() && std::env::var_os("NO_COLOR").is_none_or(|v| v.is_empty())
}

/// `s` in the SGR colour `code` (`1` bold, `2` dim, `31` red …), or plain when `colour()` is off.
pub fn paint(code: &str, s: &str) -> String {
    if colour() { format!("\x1b[{code}m{s}\x1b[0m") } else { s.to_string() }
}

fn doctor(base: Option<String>) -> Result<(), String> {
    let mut failed = 0;
    let mut say = |ok: Option<bool>, what: &str, detail: String| {
        failed += (ok == Some(false)) as u32;
        let (mark, code) = match ok { Some(true) => ("✓ ok", "32"), Some(false) => ("✗ FAIL", "1;31"), None => ("! warn", "33") };
        println!("{} {} {detail}", paint(code, &format!("{mark:<6}")), paint("1", &format!("{what:<9}")));
    };
    let here = std::env::current_dir().map_err(|e| e.to_string())?;
    match git_check() {
        Ok(v) => say(Some(true), "git", v),
        Err(e) => say(Some(false), "git", e),
    }
    let bin = claude_check();
    match &bin {
        Ok(v) => say(Some(true), "claude", v.clone()),
        Err(e) => say(Some(false), "claude", e.clone()),
    }
    match config::active() {
        Ok((n, k)) => {
            say(Some(true), "provider", config::describe(&n, k.as_deref()));
            if k.is_none() && std::env::var_os("ANTHROPIC_API_KEY").is_some() {
                say(None, "env", "ANTHROPIC_API_KEY is set: claude uses it, not your /login".into());
            }
        }
        Err(e) => say(Some(false), "provider", e),
    }

    let mut job = claude::Job { scratch: std::env::temp_dir().join(format!("rookery-doctor-{}", std::process::id())), ..Default::default() };
    match repo(&here) {
        Err(e) => say(None, "repo", format!("{e}: only the claude call is checked")),
        Ok(r) => {
            let (base, sha) = base_of(&r.root, base)?;
            say(Some(true), "repo", format!("{}, base {base} at {}, state in {}", r.root.display(), &sha[..12], r.state.display()));
            let dirty = git_text(&r.root, &["status", "--porcelain"])?.lines().count();
            if dirty > 0 {
                say(None, "checkout", format!("{dirty} uncommitted changes: a run starts from {base}'s last commit and does not see them"));
            }
            let plug = job.scratch.join("plugin");
            match steer(&r.root, &base, &sha, &steer::rookery_home().join("defaults"), &plug) {
                Ok(s) => {
                    let own: Vec<_> = s.agent_sources.iter().filter(|(_, src)| *src != "built-in").map(|(n, src)| format!("{n} ({src})")).collect();
                    let after: Vec<_> = s.workflow["after"].as_array().unwrap().iter()
                        .map(|a| format!("{} ({})", a["agent"].as_str().unwrap(), a["mode"].as_str().unwrap())).collect();
                    say(Some(true), "steering", format!(
                        "{} {} KB; after steps: {}; repo agents: {}; skills: {}",
                        if s.guide.is_empty() { "CLAUDE.md" } else { &s.guide }, s.claude_md.len().div_ceil(1024), if after.is_empty() { "none".into() } else { after.join(", ") },
                        if own.is_empty() { "none".into() } else { own.join(", ") },
                        if s.sources.is_empty() { "none".into() } else { s.sources.iter().map(|(k, v)| format!("{k} ({v})")).collect::<Vec<_>>().join(", ") }));
                    job.plugin = Some(plug);
                    job.base = base;
                    job.agents = s.agents;
                }
                Err(e) => say(Some(false), "steering", e),
            }
        }
    }
    if bin.is_ok() {
        // the memory call's shape: haiku, one turn, no tools. It proves the login, the plugin
        // and the system prompt file, and costs about a cent.
        let slot = json!({"agent": null, "skills": [], "model": "haiku", "args": ["--max-turns", "1", "--tools", ""],
                          "instructions": "rookery doctor is checking that this harness works."});
        let cwd = job.scratch.join("cwd");
        std::fs::create_dir_all(&cwd).map_err(|e| e.to_string())?;
        let t = std::time::Instant::now();
        match claude::claude(&mut job, "Reply with exactly this line and nothing else:\nSTATUS: ok", "doctor", false, &slot, false, &cwd) {
            Ok((s, _)) if s == "ok" => say(Some(true), "call", format!("haiku answered in {:.1} s for ${:.4}", t.elapsed().as_secs_f64(), job.spent)),
            Ok((s, _)) => say(Some(false), "call", format!("haiku replied STATUS: {s}, not ok")),
            Err(e) => say(Some(false), "call", e),
        }
    }
    let _ = std::fs::remove_dir_all(&job.scratch);
    if failed > 0 {
        return Err(format!("{failed} check(s) failed"));
    }
    println!("\n{}", paint("32", "All checks passed."));
    Ok(())
}

/// One command; Ctrl-C cancels it, and the repo notes learn from the run it made once it ends.
fn run(cmd: Cmd) -> Result<(), String> {
    cancel::during(|| {
        let out = command(cmd);
        memory::after();
        out
    })
}

fn command(cmd: Cmd) -> Result<(), String> {
    match cmd {
        Cmd::Doctor { base } => doctor(base),
        Cmd::New { title, body, file, base, mcp } => {
            let body = match file {
                Some(f) => std::fs::read_to_string(&f).map_err(|e| format!("{}: {e}", f.display()))?,
                None => body.unwrap_or_default(),
            };
            plan::new(&title.join(" "), &body, base, mcp)
        }
        Cmd::Reply { n, text, mcp } => plan::reply(n, &text.join(" "), mcp),
        Cmd::Approve { n, max_usd, mcp } => approve::approve(n, max_usd, mcp),
        Cmd::Review { range, note, mcp } => review::review(range, note, mcp),
        Cmd::Ask { n, note, max_usd, mcp } => approve::ask(n, &note.join(" "), max_usd, mcp),
        Cmd::Show { n } => approve::show(n),
        Cmd::Ls => items::ls(),
        Cmd::Log { n } => items::log(n),
        Cmd::Drop { n, force } => items::drop_item(n, force),
        Cmd::Memory { clear } => memory::memory(clear),
        Cmd::Config { provider, forget } => config::config(provider, forget),
    }
}

const GUIDE: &str = "\
1. Describe a change. rookery writes a plan and a task list, and asks when something is unclear.
2. Answer its questions, or approve the plan. Nothing is edited before you approve.
3. Each task runs in a fresh Claude session in its own worktree; rookery commits each one.
4. An advisory review runs at the end. Nothing is pushed: the branch is yours.
5. Ask about the result, or ask for a change. Ctrl-C stops a run; what is committed stays.";

/// The logo with the name beside it, all at once, when stdout is a colour terminal wide enough:
/// 28 characters wide, from 70 columns; none below that, piped or under NO_COLOR.
fn banner() -> bool {
    if !colour() {
        return false;
    }
    if !matches!(crossterm::terminal::size(), Ok((w, _)) if w >= 70) {
        return false;
    }
    let art = logo::LOGO;
    let mid = art.len() / 2;
    println!();
    for (i, line) in art.iter().enumerate() {
        match i {
            _ if i + 1 == mid => println!("  {line}  \x1b[1mrookery\x1b[0m {}", env!("CARGO_PKG_VERSION")),
            _ if i == mid => println!("  {line}  \x1b[2mplan · approve · task by task\x1b[0m"),
            _ => println!("  {line}"),
        }
    }
    println!();
    true
}

/// The top of the prompt: the repo's board when it has items; else what rookery does, where it
/// is, and the commands that exist now.
fn guide() {
    if !banner() {
        println!("rookery {}: {}\n", env!("CARGO_PKG_VERSION"), Cli::command().get_about().unwrap());
    }
    let here = std::env::current_dir().unwrap_or_default();
    let at = repo(&here).and_then(|r| base_of(&r.root, None).map(|(b, _)| (r, b)));
    let repo_line = || match &at {
        Ok((r, b)) => println!("{}     {} {}", paint("1", "Repo"), paint("36", &r.root.display().to_string()), paint("2", &format!("(base {b})"))),
        Err(e) => println!("{}     {}", paint("1", "Repo"), paint("33", &format!("none: {e}. Start rookery inside a git repo."))),
    };
    let board = at.as_ref().map(|(r, _)| items::board(r)).unwrap_or_default();
    if !board.is_empty() {
        repo_line();
        println!();
        items::print_board(&board);
        println!("{}\n", paint("2", "Type / for commands · /help for all of them"));
        return;
    }
    println!("{}", paint("1", "How it works"));
    for l in GUIDE.lines() {
        println!("  {l}");
    }
    println!();
    repo_line();
    println!("\n{}  {}", paint("1", "Commands"), paint("2", "(type /<command> here, or run `rookery <command>` from a shell)"));
    // the flow's commands in full; the rest by name, so the guide stays short as commands grow
    let (main, rest): (Vec<_>, Vec<_>) = commands().into_iter().partition(|(n, _)| FLOW.contains(&n.as_str()));
    for (name, about) in main {
        println!("  {} {about}", paint("38;2;168;204;104", &format!("{name:<9}"))); // the logo's light green
    }
    let rest: Vec<_> = rest.iter().map(|(n, _)| &n[1..]).filter(|n| *n != "help").collect();
    println!("  {} Every command and its options; also {}", paint("38;2;168;204;104", &format!("{:<9}", "/help")), rest.join(", "));
    println!();
}

/// A typed line that is no command: haiku answers it and names the command to use. The memory
/// call's shape (one turn, no tools, an empty cwd), no run logged. One session per prompt until
/// /clear, resumed after its first reply, so a follow-up has context.
/// -> the one command it proposes (`RUN: /reply 5`), which the prompt offers to run.
fn chat(line: &str, cmds: &[(String, String)], session: &mut Chat) -> Result<Option<String>, String> {
    let list = cmds.iter().map(|(n, a)| format!("{n}  {a}")).collect::<Vec<_>>().join("\n");
    // the board, so "ask the questions again" names an item; titles and phases only, never a plan
    let items = std::env::current_dir().map_err(|e| e.to_string()).and_then(|d| repo(&d))
        .map(|r| items::board(&r).into_iter().flat_map(|(_, c)| c)
            .map(|c| format!("#{}  {}  {}  next: {}", c.n, c.title, c.phase, if c.next.is_empty() { "running now" } else { &c.next }))
            .collect::<Vec<_>>().join("\n"))
        .ok().filter(|s| !s.is_empty()).unwrap_or_else(|| "none".into());
    let p = text::fmt(&text::prompt("chat"), &[("commands", list), ("items", items), ("line", line.to_string())]);
    let slot = json!({"agent": null, "skills": [], "model": "haiku", "args": ["--max-turns", "1", "--tools", ""]});
    let mut job = claude::Job { scratch: std::env::temp_dir().join(format!("rookery-chat-{}", std::process::id())), ..Default::default() };
    let cwd = job.scratch.join("cwd");
    std::fs::create_dir_all(&cwd).map_err(|e| e.to_string())?;
    // the same cwd path every line: claude finds a session to resume by its cwd
    let out = cancel::during(|| claude::claude(&mut job, &p, &session.key, session.msgs > 0, &slot, false, &cwd));
    let _ = std::fs::remove_dir_all(&job.scratch);
    let (_, reply) = out?;
    session.msgs += 1;
    session.ctx = claude::session().1;
    // haiku sometimes ends a sentence with the marker; claude() asked again for it alone, so drop it here
    let reply = reply.trim_end().strip_suffix("STATUS: ok").unwrap_or(&reply).trim_end();
    let run = regex::Regex::new(r"(?m)^[ \t]*`?RUN:[ \t]*`?(/[^`\n]+?)`?[ \t]*$").unwrap();
    let cmd = run.captures(reply).map(|m| m[1].trim().to_string());
    println!("{}\n", run.replace_all(reply, "").trim_end());
    Ok(cmd)
}

/// A line of words at the prompt: the chat answers, and the command it proposes runs once the
/// user picks Run. Piped, nothing runs: the command is printed.
fn talk(line: &str, cmds: &[(String, String)], session: &mut Chat, boxed: bool) {
    let cmd = match chat(line, cmds, session) {
        Ok(Some(c)) if boxed => c,
        Ok(Some(c)) => return println!("{} {c}\n", paint("1", "run:")),
        Ok(None) => return,
        Err(e) => return eprintln!("rookery: {e}"),
    };
    let rows = [format!("Run {cmd}"), "No".to_string()];
    if !matches!(input::pick("", "enter picks · esc cancels", &rows, 0, ""), Ok(Some((0, _)))) {
        return;
    }
    println!("> {cmd}");
    let mut args = words(&cmd).unwrap_or_default();
    if let Some(a) = args.first_mut() {
        *a = a.trim_start_matches('/').to_string();
    }
    match Cli::try_parse_from(std::iter::once("rookery".to_string()).chain(args)) {
        Ok(Cli { cmd: Some(c) }) => if let Err(e) = run(c) { eprintln!("rookery: {e}") },
        Ok(Cli { cmd: None }) => {}
        Err(e) => { let _ = e.print(); }
    }
}

/// The prompt's one chat session: its key, and what the status line says of it.
#[derive(Default)]
struct Chat {
    key: String,
    msgs: u32,
    ctx: Option<(u64, u64)>, // tokens in its context after the last reply, and the model's window
}

/// 4200 -> 4.2k, 200000 -> 200k, 1000000 -> 1M
fn kilo(n: u64) -> String {
    match n {
        ..1_000 => n.to_string(),
        ..10_000 => format!("{:.1}k", n as f64 / 1e3),
        ..1_000_000 => format!("{}k", n / 1_000),
        _ => format!("{}M", (n as f64 / 1e6 * 10.0).round() / 10.0),
    }
}

/// The line above the box, as (text, colour) parts, most needed first, since a narrow terminal
/// leaves off the last: the provider, the repo and base, the chat's messages and context, and
/// what this session has spent. Read at each prompt, so a /config or a checkout shows at once.
fn status_parts(chat: &Chat) -> Vec<(String, &'static str)> {
    let mut parts = vec![];
    if let Ok((n, k)) = config::active() {
        parts.push((format!("● {}", config::describe(&n, k.as_deref())), "38;2;168;204;104")); // the logo's light green
    }
    if let Ok(r) = std::env::current_dir().map_err(|e| e.to_string()).and_then(|d| repo(&d)) {
        let name = r.root.file_name().map_or(String::new(), |n| n.to_string_lossy().into_owned());
        let base = base_of(&r.root, None).map(|(b, _)| format!(" @ {b}")).unwrap_or_default();
        parts.push((format!("{name}{base}"), "36"));
    }
    if chat.msgs > 0 {
        parts.push((format!("chat {} msg{}", chat.msgs, if chat.msgs == 1 { "" } else { "s" }), "2"));
    }
    if let Some((used, window)) = chat.ctx {
        let pct = used as f64 / window.max(1) as f64;
        let fill = ((pct * 8.0).ceil() as usize).clamp(1, 8);
        let code = if pct < 0.5 { "32" } else if pct < 0.8 { "33" } else { "31" };
        parts.push((format!("ctx {}{} {}/{}", "▰".repeat(fill), "▱".repeat(8 - fill), kilo(used), kilo(window)), code));
    }
    let (usd, _) = claude::session();
    if usd > 0.0 {
        parts.push((format!("${usd:.3} this session"), "2"));
    }
    parts
}

/// The commands the guide lists in full: the flow, in order. The rest are named after /help.
const FLOW: [&str; 5] = ["/new", "/reply", "/approve", "/ask", "/review"];

/// What can be typed at the prompt, as (/name, what it does): clap's commands, then help and exit.
fn commands() -> Vec<(String, String)> {
    let mut all: Vec<_> = Cli::command().get_subcommands()
        .map(|c| (format!("/{}", c.get_name()), c.get_about().map(|a| a.to_string()).unwrap_or_default())).collect();
    all.push(("/help".into(), "List every command, or show one's options: /help <command>".into()));
    all.push(("/clear".into(), "Clear the screen and this prompt's history, and start fresh".into()));
    all.push(("/exit".into(), "Leave rookery (or Ctrl-C twice, or Ctrl-D)".into()));
    all
}

/// A typed line -> args: whitespace splits, a quote at the start of a word groups to its match.
/// No escapes: a prompt line, not a shell. A quote inside a word (`don't`) is a letter.
fn words(line: &str) -> Result<Vec<String>, String> {
    let (mut out, mut cur, mut quote, mut any) = (vec![], String::new(), None, false);
    for ch in line.chars() {
        match (quote, ch) {
            (Some(q), c) if c == q => quote = None,
            (Some(_), c) => cur.push(c),
            (None, '"' | '\'') if !any => (quote, any) = (Some(ch), true),
            (None, c) if c.is_whitespace() => if any { out.push(std::mem::take(&mut cur)); any = false },
            (None, c) => (cur.push(c), any = true).1,
        }
    }
    if quote.is_some() { return Err("a quote is not closed".into()) }
    if any { out.push(cur) }
    Ok(out)
}

/// `rookery` alone: the guide, then one command per line until exit or end of input. On a
/// terminal each line is typed in the box (`input`); piped, it is read plainly after `rookery> `.
fn prompt() {
    use std::io::IsTerminal;
    guide();
    preflight(true);
    let boxed = std::io::stdin().is_terminal() && std::io::stdout().is_terminal();
    let cmds = commands();
    let placeholder = format!("Type / for commands, e.g. {} what to change", cmds[0].0);
    let mut history = Vec::<String>::new();
    let new_chat = || Chat { key: format!("chat-{}-{}", std::process::id(), claude::now()), ..Default::default() };
    let mut session = new_chat();
    loop {
        let line = if boxed {
            match input::line(&history, &placeholder, &cmds, &status_parts(&session)) {
                Ok(Some(l)) => l,
                Ok(None) => return,
                Err(e) => { eprintln!("rookery: {e}"); return }
            }
        } else {
            print!("rookery> ");
            let _ = std::io::stdout().flush();
            // a line at a time, never a held lock: a command may read the next line itself (config's key)
            let mut l = String::new();
            if !matches!(std::io::stdin().read_line(&mut l), Ok(n) if n > 0) { println!(); return }
            l.trim_end_matches(['\r', '\n']).to_string()
        };
        if history.last() != Some(&line) { history.push(line.clone()) }
        let mut args = match words(&line) {
            Ok(a) => a,
            Err(e) => { eprintln!("rookery: {e}"); continue }
        };
        if args.first().is_some_and(|a| a == "rookery") { args.remove(0); }
        // `/new` as the menu shows it; `new` works too, as from a shell
        let slashed = args.first().is_some_and(|a| a.starts_with('/'));
        if let Some(a) = args.first_mut().filter(|a| a.starts_with('/')) { a.remove(0); }
        match args.first().map(String::as_str) {
            None => continue,
            Some("exit" | "quit") => return,
            Some("clear") => {
                history.clear();
                session = new_chat();
                if boxed {
                    use crossterm::{cursor, terminal::{Clear, ClearType}};
                    let _ = crossterm::execute!(std::io::stdout(), Clear(ClearType::All), Clear(ClearType::Purge), cursor::MoveTo(0, 0));
                }
                guide();
                continue;
            }
            Some(w) if !slashed && !cmds.iter().any(|(n, _)| &n[1..] == w) => {
                // words, not a command ("hi", "fix the login bug"): told which command to use
                talk(&line, &cmds, &mut session, boxed);
                continue;
            }
            _ => {}
        }
        match Cli::try_parse_from(std::iter::once("rookery".to_string()).chain(args)) {
            Ok(Cli { cmd: Some(cmd) }) => if let Err(e) = run(cmd) { eprintln!("rookery: {e}") },
            Ok(Cli { cmd: None }) => {}
            // words that start with a command's name ("ask the questions again"): the chat reads them
            Err(e) if !slashed && e.use_stderr() => talk(&line, &cmds, &mut session, boxed),
            Err(e) => { let _ = e.print(); }
        }
    }
}

fn main() -> ExitCode {
    cancel::install();
    let Some(cmd) = Cli::parse().cmd else {
        prompt();
        return ExitCode::SUCCESS;
    };
    // doctor checks them itself, in its own lines
    if !matches!(cmd, Cmd::Doctor { .. }) {
        preflight(matches!(cmd, Cmd::New { .. } | Cmd::Reply { .. } | Cmd::Approve { .. } | Cmd::Ask { .. } | Cmd::Review { .. }));
    }
    match run(cmd) {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("rookery: {e}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn words_split_like_a_prompt() {
        assert_eq!(super::words(r#"reply 3 "use sqlite" don't 'a b'"#).unwrap(), ["reply", "3", "use sqlite", "don't", "a b"]);
        assert_eq!(super::words(r#"new """#).unwrap(), ["new", ""]);
        assert!(super::words(r#"new "open"#).is_err());
        assert!(super::words("   ").unwrap().is_empty());
    }

    #[test]
    fn title_and_reply_take_the_rest_of_the_line() {
        use clap::Parser;
        let parse = |l: &str| super::Cli::try_parse_from(std::iter::once("rookery".to_string()).chain(super::words(l).unwrap()));
        let Some(super::Cmd::New { title, base, .. }) = parse("new fix the login bug --base dev").unwrap().cmd else { panic!() };
        assert_eq!((title.join(" "), base.as_deref()), ("fix the login bug".into(), Some("dev")));
        let Some(super::Cmd::Reply { n, text, .. }) = parse(r#"reply 3 use sqlite, don't "a  b""#).unwrap().cmd else { panic!() };
        assert_eq!((n, text.join(" ")), (3, "use sqlite, don't a  b".into()));
        assert!(parse("new").is_err());
    }

    #[test]
    fn token_counts_read_short() {
        assert_eq!([999, 4_200, 12_345, 200_000, 1_000_000, 1_500_000].map(super::kilo), ["999", "4.2k", "12k", "200k", "1M", "1.5M"]);
    }

    #[test]
    fn logo_lines_are_even() {
        let esc = regex::Regex::new("\x1b\\[[0-9;]*m").unwrap();
        assert_eq!(super::logo::LOGO.len(), 14);
        for l in super::logo::LOGO {
            assert_eq!(esc.replace_all(l, "").chars().count(), 28, "{l:?}");
            assert!(l.ends_with("\x1b[0m"));
        }
    }
}
