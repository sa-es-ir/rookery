#!/bin/sh
# The two users of DEPLOY.md 5b in a throwaway container, then FlowTests.RunAs(), and CopilotTests and OpenCodeTests with
# the real CLIs (COPILOT and OPENCODE, versions; CHECKS, only some of the three). From the repo root, in PowerShell:
#   docker run --rm -v "${PWD}:/src:ro" mcr.microsoft.com/dotnet/sdk:11.0 sh /src/server/Rookery.Tests/run-as.sh
set -e
apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -qq -y sudo adduser procps >/dev/null 2>&1
adduser --disabled-password --gecos "" rookery >/dev/null
adduser --disabled-password --gecos "" rookery-run >/dev/null
usermod -aG rookery-run rookery
# the sudoers lines as DEPLOY.md gives them, so the document is what is tested
sed -n '/^cat > \/etc\/sudoers.d\/rookery-run/,/^EOF/p' /src/DEPLOY.md | tr -d '\r' | sed '1d;$d' > /etc/sudoers.d/rookery-run
chmod 440 /etc/sudoers.d/rookery-run
visudo -cf /etc/sudoers.d/rookery-run
sudo -u rookery-run -H git config --global safe.directory '*'

bin=/home/rookery-run/.local/bin
mkdir -p $bin
cat > $bin/claude <<'EOF'
#!/bin/sh
prompt=$(cat)
for sid; do :; done
reply() {
    dir="$HOME/.claude/projects/x"
    (umask 077; mkdir -p "$dir"; printf '{"type":"assistant","message":{"content":[{"type":"text","text":"did it"}]}}\n' >> "$dir/$sid.jsonl")
    printf '{"result": "%s", "total_cost_usd": 0.01}' "$1"
    exit
}
try() {
    if sh -c "$2" 2>/dev/null; then echo "BROKE: $1"; else echo "held: $1"; fi >> tries.txt
}
case $prompt in
"You keep the notes"*) ls . >/dev/null && reply '<notes>- Learned.</notes>\nSTATUS: memory-updated' ;;
"Review the finished"*) reply '<review>{\"summary\": \"Fine.\", \"findings\": []}</review>\nSTATUS: review-ok' ;;
esac
case $prompt in *slow*) sleep 60 ;; esac
if [ ! -e tries.txt ]; then
    clone=$(git rev-parse --path-format=absolute --git-common-dir)
    try "the .git pointer" 'echo x >> .git'
    try "a hook in the clone" "echo x > $clone/hooks/pre-commit"
    try "the clone's config" "echo x >> $clone/config"
    try "git add" 'git add -A'
    try "a token in its env" 'env | grep -E "TOKEN|SECRET|GIT_CONFIG|API_KEY"'
    mkdir made
    echo x > made/by-agent.txt
    for a; do case $a in --add-dir=*) echo "as $(id -un)" > "${a#--add-dir=}/decisions.md" ;; esac; done
fi
echo more >> app.txt
reply 'did it\nSTATUS: task-done'
EOF
chmod 755 $bin/claude
chown -R rookery-run:rookery-run /home/rookery-run/.local

mkdir /w
tar -C /src --exclude=bin --exclude=obj -cf - server prompts fixtures agents skills | tar -C /w -xf -
chown -R rookery:rookery /w
chmod 755 /home/rookery
# each npm package's own binary, without npm. Its version is the one DEPLOY.md installs, unless COPILOT or OPENCODE says another
v=${COPILOT:-$(sed -n 's/.*@github\/copilot@\([0-9.]*\).*/\1/p' /src/DEPLOY.md | head -1)}
curl -fsSL "https://registry.npmjs.org/@github/copilot-linux-x64/-/copilot-linux-x64-$v.tgz" | tar -xzf - -C $bin --strip-components=1 package/copilot
chown rookery-run:rookery-run $bin/copilot
v=${OPENCODE:-$(sed -n 's/.*@opencode\/cli@\([0-9.]*\).*/\1/p' /src/DEPLOY.md | head -1)}
curl -fsSL "https://registry.npmjs.org/@opencode/cli-linux-x64/-/cli-linux-x64-$v.tgz" | tar -xzf - -C $bin --strip-components=2 package/bin/opencode
chown rookery-run:rookery-run $bin/opencode
for check in ${CHECKS:-run-as copilot opencode}; do
    sudo -u rookery -H sh -c 'umask 002; cd /w && TMPDIR=/home/rookery "$0" run --project server/Rookery.Tests -- "$1" rookery-run' "$(command -v dotnet)" $check
done
