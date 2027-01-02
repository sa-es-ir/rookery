# Harnesses

A harness is the command-line agent that does the work of a run. It reads the code, runs commands and edits files. The model behind it comes from the provider of the API key. Refer to [API keys](keys.md).

Rookery runs on three harnesses:

| Harness | Made by | On the server |
|---|---|---|
| Claude Code | Anthropic | Always installed. This is the default. |
| GitHub Copilot CLI | GitHub | Optional. The operator installs it. |
| OpenCode | Anomaly | Optional. The operator installs it. |

All three use the same API keys: Anthropic, DeepSeek or Z.ai (GLM). You do not need a GitHub Copilot subscription or an OpenCode account.

## What stays the same

The harness does not change the workflow. The plan, your approval, the tasks, the review and the draft pull request are the same.

The safety rules are also the same on each harness:

- The agent cannot run `git push` or `gh`.
- The agent gets its instructions, skills and agents from the base branch.
- Hooks, plugins, MCP servers and settings in the repository do not load.
- The daily limits apply to each agent call.

Refer to [Safety and limits](safety.md).

## Select a harness

You can select the harness for your own GitHub account when one of your own API keys is selected:

1. In the portal, select **API keys** in the menu on the left.
2. Under **Harness**, select a harness. The list shows only the harnesses that the operator installed.

The change applies from the next job. A job that runs now stays on its harness.

**Default** is the harness that the operator selected. If you do not select one of your own keys, the operator selects the harness. The operator also selects it for an organization.

An issue that started on one harness can continue on a different one. The new harness reads the plan and the decisions from the files of the issue. There is one exception: when you answer a question about a plan, the harness that asked the question continues.

## Differences

- OpenCode ignores the `tools` and `skills` keys of your own agents. The agent gets the standard tools.
- The Claude subscription of an operator runs only on Claude Code.
- The [local CLI](cli.md) runs only on Claude Code.

GitHub Copilot is a trademark of GitHub. OpenCode is a trademark of Anomaly. Claude is a trademark of Anthropic. These companies do not sponsor or endorse Rookery.
