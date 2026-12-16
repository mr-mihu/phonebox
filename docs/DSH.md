# DeepSeek Harness approval prompts

PhoneBox can show [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) (DSH) approval prompts on the
phone, with the same Allow / Deny card used for Claude Code, Codex, Cursor and Pi. A small DSH plugin
([dsh-plugin](../dsh-plugin)) is the DSH half: it shows the prompt on the phone and on the computer at the same time,
and the answer that arrives first wins.

Unlike the other agents, DSH has no hook file to install. The plugin posts each `PermissionRequest` to the agent over
loopback itself, so nothing is written into DSH's settings and nothing needs reloading.

## What the phone shows

The tool and the reason DSH gives for asking, labelled `DSH`. The card names no project: DSH's approval seam carries
neither the tool arguments nor the session's workspace, and the directory the host process was started in is not where
the command runs. The reason DSH writes for the prompt is the only detail there is.

That also means **the card shows no command or file, so Allow on the phone approves a tool call without showing what it
will run.** Every DSH card is marked high risk for that reason, and the computer's own prompt, which can show more,
is offered at the same time.

Allow and Deny travel back to DSH's approval seam and decide that one tool call. DSH has no "always allow" outcome, so
the card offers Allow and Deny only.

## What leaves the computer

Nothing. The plugin posts to `127.0.0.1:8765` on the same computer, the documented loopback the agent already uses for
the other agents' hooks; see the local-connection rows in [PRIVACY.md](../PRIVACY.md). It sends the tool name, the
reason, DSH's approval id and the tool call id, and only for the tool calls it forwards. It reads no DSH session,
conversation history or tool arguments.

## Sessions on the phone

PhoneBox can also list recent DSH sessions on the AI sessions widget, next to Claude Code's, Codex's and the others.
That is a separate, **off-by-default** switch: **Settings › General › DeepSeek Harness › Show DSH sessions**. It works
without the plugin — the agent reads DSH's own session logs under `$DSH_HOME/sessions` (or `~/.dsh/sessions`), or
under the folder **DSH home** names when you set one: a machine that keeps several DSH homes (a test instance next to
the desktop app) reads only the one you point it at.

Each row shows the project the session runs in, its model and reasoning effort, the token counters DSH reports, the
context window DSH states in `request/context` (not `maxTokens`, which is the output cap), the last tool it called, and
what it is doing: **Working** while a turn is open, **Waiting** while an approval is unanswered, and idle otherwise. A
log that stopped growing for three minutes counts as idle, so a DSH that was closed does not leave a row that claims
to be waiting for you. A very long log is read from its last frames, so the row keeps showing the newest state.

The title DSH draws is your first prompt, so it travels only while **Show DSH session titles on the phone** is also on;
with it off the row is named after the project and the first four characters of the session id. Nothing is read at all
while the session switch is off.
Opening a session shows its recent messages and steps, the same panel Claude Code's sessions have, behind a third
**off-by-default** switch: **Show the conversation on the phone**. A step shows the tool name and, where the tool call
has one, a file name, the program a command starts with or a web host — never the command line, the arguments or the
tool output.
## Requirements

- DSH with the `approval` service (any current release).
- PhoneBox running on the same computer, with **Ask on the phone** switched on in
  **Settings › General › DeepSeek Harness** (under **AI agents**), and a phone paired.

## 1. Turn it on in PhoneBox

Open **Settings › General › DeepSeek Harness** (under **AI agents**) and switch on **Ask on the phone**.

## 2. Install the plugin in DSH

In the same card, choose the DSH profile to install into and press **Install plugin**. The list is read from
`$DSH_HOME/profiles` (else `~/.dsh/profiles`): `desktop` is the DeepSeek Harness desktop app's profile, and the other
names are profiles such as the CLI's `web`. PhoneBox writes the `dsh-plugin` bundle (embedded in the agent) to its
own data folder and runs that profile's DSH CLI (`dsh plugin --profile <name> add link:<folder>`), which also selects
the bundle in `dsh.profile.bundles`. Restart DeepSeek Harness afterwards. **Remove plugin** runs the matching
`dsh plugin --profile <name> remove dsh-phonebox-bridge`.

Without PhoneBox's button, install the same bundle from DSH's **Plugins** page with **Add plugin** and pick the
`dsh-plugin` folder, or run `dsh plugin --profile <name> add link:<absolute path to dsh-plugin>` (the `plugin_manager`
tool's `action: install_bundle` does the same).

The plugin registers one `approval/request` answerer. Disable or remove the bundle to stop showing prompts on the
phone; DSH's approval prompts keep working in its own UI either way.

## 3. Configuration

The bundle's own `cordis.patch.yml` carries the settings; override them under the bundle id in the profile's
`cordis.patch.yml` when needed:

```yaml
- id: dsh-phonebox-bridge
  name: 'dsh-phonebox-bridge'
  config:
    phoneboxUrl: http://127.0.0.1:8765   # where the PhoneBox agent listens
    answerTools: []                      # tool names to forward; empty forwards every tool
    dualPrompt: true                     # false shows the prompt only on the computer
    timeoutMs: 80000                     # drop the phone card after this long and wait on the computer card
    unreachableCooldownMs: 30000         # after a failed connection, skip the phone leg for this long
```

`answerTools` is the one to reach for on a busy machine: listing, say, `["Bash"]` forwards shell commands and leaves
file edits to the computer.

## When PhoneBox is not running

The prompt stays on the computer, exactly as if the plugin were not installed: an unreachable phone is no answer, not a
failure. DSH logs one line naming the address and the socket error, then skips the phone for
`unreachableCooldownMs`, so a stopped PhoneBox costs one connection attempt per window rather than one per prompt.
Starting PhoneBox resumes the dual prompt on the next approval after the window ends.

## Tests

```sh
cd dsh-plugin && npm test
```

The suite runs the approval race against a stand-in agent on a random loopback port: the phone answering first, the
computer answering first, a denial, a phone that never answers, a phone that cannot be reached, a dropped connection,
a cancelled tool call and a throwing computer-side answerer. It needs no phone, no DSH and no network.

## Troubleshooting

- **No prompt on the phone.** Check the PhoneBox switch in step 1, that the phone is paired, and the plugin row is
  enabled. DSH shows a `[dsh-phonebox-bridge] PhoneBox … is unreachable` warning in its log when the plugin cannot
  reach the agent; that warning also means the computer card is the one deciding.
- **Prompts arrive twice.** Two answerers are registered, usually the plugin installed twice (once as a bundle and once
  as a `link:` dependency). Keep one.
- **The plugin row is disabled and the Plugins page says the current profile's patch cannot address it uniquely.**
  The profile's `cordis.patch.yml` has an extra `insert` row with the same `id: dsh-phonebox-bridge` as the bundle's
  own patch (usually an older manual insert with `name: '@local/dsh-phonebox-bridge'`). That gives the profile two
  rows with one id, which the Plugins page cannot address. Remove the extra `insert` entry and any matching
  `disabled: true` override for `dsh-phonebox-bridge` from the profile's `cordis.patch.yml`; keep the dependency and
  its entry in `dsh.profile.bundles`, then restart DSH. The bundle's own patch now supplies the only row.
