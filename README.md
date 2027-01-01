<div align="center">

# Amarin Admin AI

**A chat with an AI model that manages this computer.**

Ask in plain words, and the program does the work: it reads the Windows logs, edits the registry,
fixes services and disks, installs and updates software. Before anything that can't be undone, it
asks you and waits for your answer.

[![Release](https://img.shields.io/github/v/release/Qvisono/Amarin-Admin-AI?label=release&color=0078D6)](https://github.com/Qvisono/Amarin-Admin-AI/releases/latest)
![Platform](https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D6?logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
![License](https://img.shields.io/badge/GPL--3.0-blue)

<img src="Amarin%20Admin%20AI/Assets/Guide/app-01-chat.png" width="860" alt="Main window with a conversation">

</div>

---

## What it is

A chat window on your desktop. It is a single `.exe` that needs no installation. Answers come from
the models of the services you choose, paid with your own key: [Venice.ai](https://venice.ai),
[OpenRouter](https://openrouter.ai), [Polza.ai](https://polza.ai), or directly OpenAI, Anthropic (Claude), Google Gemini, xAI
(Grok), DeepSeek, Kimi, Mistral, Z.ai (GLM), Qwen and Groq. A reseller or gateway with an
OpenAI- or Anthropic-compatible API works too: give the program its address. You can use several
services at once and give different tasks to different models. Conversations stay on your disk.

Unlike a chat in the browser, the model here does more than write text. It has about forty tools
on this computer: PowerShell, the registry, services and scheduled tasks, disks and SMART, the
network and the firewall, event logs, `winget`, SFC and DISM, restore points, screenshots, the
clipboard, web search and reading web pages. So instead of advice like "open Device Manager and
take a look", you get the job done and a report on what was done.

When a task needs more than one answer, the chat hands it to an agent. The agent works step by
step, picks its own tools and comes back with the result. Every tool call is listed in the
conversation, and you can expand it to see the details. The program chooses between a light model
and a strong one by the task itself, not by how long the message is, and anything about your
safety or the safety of this computer always gets the strong one.

The agent can also work in program windows with the mouse and keyboard, once you turn it on in
**Settings → Security**. It does so only when its own tools can't reach the goal or you asked for
the work to be done in a program's window. The agent does it itself, with everything it already
knows about the task: it reads the window's controls, looks at the screen when it needs to, and
clicks, types and scrolls, doing a few predictable steps at once and checking the result. Ask to
be shown instead, and it highlights each place while you click yourself. Meanwhile the edges of
your screens glow, the pointer turns into the pink Amarin pointer, and the program folds into a
small panel with the current step and **Stop**. In the normal access mode it does what you asked
without asking you again.

Asking again doesn't throw away the previous answer. **Retry** and editing your question keep the
earlier answer, and everything after it, as a separate version. The ‹ 2/3 › arrows under the
message switch between versions.

You can reply to any part of an earlier answer, even one from the start of a long chat: select a
passage and press **Reply**. The model receives exactly those words, marked as the part you are
answering.

You can teach it things once. **Settings → Instructions** holds your own notes on specific topics:
a name, a few trigger words and the text. The chat model sees only the names and trigger words.
When a message touches one of these topics, the model reads the instruction and follows it, and the
reply shows which instruction was used. Instructions are plain Markdown files. You can turn them
off, export and import them.

It works with documents. The chat reads Word, Excel, PowerPoint and PDF files, creates folders,
Word, Excel, PDF and text files and saves pictures, and changes existing files in place: a
paragraph, a few cells, a set of pages. Each result comes back as a card with its path that opens
the file, shows it in its folder or copies it. An attached document reaches the model as text
with a table of contents, and the model edits only what it read in the same chat, so it never
works from an old version.

It can do things later. Ask the chat to remind you, to run a task with the agent, to run a
command, or to reopen the programs that were open when the computer was turned off: at a time,
after a delay, when the computer has been on for a while, the next time it is turned on, or when
a condition becomes true, once or on a repeat. Reminders come as cards in the corner with
**Done** and **Snooze** and a soft chime, and results arrive in the chat where the task was set.
If the program is closed, Windows Task Scheduler starts it when a task is due.

It can also work without being asked. With **scheduled tasks**, the agent checks the computer
daily, weekly or at startup, in read-only mode (a task you allow can also use the mouse), and
leaves a report as a chat. If something needs
attention, you get a notification. The **PC health** panel shows disks, memory, protection, recent
errors and pending updates on one screen. An action you want to repeat can be saved as a
**recipe** and run again without a model. For bigger jobs, the agent can first send a **plan** for
you to approve. A chat can work on **another computer** over PowerShell Remoting, and you can add
tools from **MCP servers** to the built-in ones.

Hundreds of chats stay easy to manage: folders, tags and an archive, full-text search across all
chats, export to Markdown, HTML or PDF, per-chat settings, a separate draft for each chat, voice
input, and the cost of the whole chat next to an estimate for the next answer. Select several
chats by dragging a frame over the list or with Ctrl+A, and pin, move, tag, archive, share,
export or delete them in one go; Shift+Del deletes the selection after asking. A chat can be sent
or moved to another profile on the same computer. Pressing the mouse wheel in a long chat or list
scrolls it by itself, faster the farther you move the mouse.

For **live dictation**, add an OpenRouter key with Realtime access. In **Settings > General >
Voice input**, select **In the cloud** and choose an Inworld STT Realtime or Voxtral Mini
Realtime model. Click the microphone or hold it while speaking. Audio goes to OpenRouter
as you speak, and a live preview appears above your draft. Stop to insert the transcript
at the cursor, or press Esc to cancel. Review the text before sending.

And there is **Rosa**, a small pink pixel fox who sits on the edge of the message box, or on any
other edge you put him on. He follows the cursor, reads along (a smart face for code and science,
trembling at a virus, comfort when you were scammed or feel sad), shows how he feels with a face,
a small icon over his head and a pose, gets bored, sleepy and offended, and knows that your
messages in the chat are for the assistant, not for him. Stroke his head to pet him, boop his
nose, pick him up and throw him, play ball, have him chase and catch a laser dot, play hide and
seek or tag (**End the game** in his menu stops any game), or talk to him. Left alone, he finds something to do: lies down, struts, chases his own tail or invites
you to play, never while you type, and now and then he thinks on his own. His answers follow
his mood and what you did with him today: pull his tail and he answers prickly, play with him and
he is warm. He remembers your talks with him and keeps short notes about you, which you can read
and erase; **Chat** in his menu opens a small panel above him with your past talks and a field to
write to him, without covering the program. Each profile has
its own Rosa with its own friendship: pink eyes when he likes you, blue when he doesn't.
Friendship is earned slowly: it grows by at most 6 a day and falls by up to 18, a wrong weighs
twice as much as before, and he remembers it. While he does, kindness warms him less, and only
kind days without wrongs make him forget, not hours. Forget him for days and he sulks and demands
attention; annoy him and he may refuse to talk or to be picked up, bite free of your hand, bite
the cursor and knock it aside (only with **Mischief** on), press **New chat** or tap the chat
list, never while you type. Every day he writes a short diary entry about you. He has his own model slot and
only two tools of his own, web search and running away, with no access to the program's tools.
His model sees only the text you send, never attachments or answers, and that can be turned off.
**Settings → Models → Rosa the fox** hides him, changes his size and shows your friendship and his
diary.

---

## What it looks like

<div align="center">

<img src="Amarin%20Admin%20AI/Assets/Guide/app-02-confirm.png" width="780" alt="Confirmation request">

<sup>The agent reports every step and stops before anything that can't be undone. It explains in
plain words what is about to happen, and the exact command is under the arrow.</sup>

<img src="Amarin%20Admin%20AI/Assets/Guide/app-03-models.png" width="780" alt="Choosing a model">

<sup>The model and the reasoning level are in the row under the input field, next to the account
balances and the context fill. Every answer shows its price, so spending never comes as a
surprise.</sup>

</div>

---

## Installation

**1. Download the program.** The [Releases](https://github.com/Qvisono/Amarin-Admin-AI/releases/latest)
page has one file, `Amarin-Admin-AI-v<version>-win-x64.exe`, and `SHA256SUMS` with its checksum.
You don't need to install .NET: it is built in.

**2. Give the program a key.** A key from any of the services above will do. Paste it into
**Settings → Keys & spending → Add key**; for most services the program recognizes the key and
picks the service by itself. For a reseller or gateway, choose **Custom server** and paste its
address: the program finds out which protocol it speaks without running a model. The key is
stored on disk encrypted by Windows, so only your user account can read it. You can add as many
keys as you like, name them and assign each task its own key, and a key's menu sends it to another
profile on this computer. If a key came as a package of tokens, set its limit in the key's menu
and the program shows what's left. The same page shows the account balances and a chart of
spending by day; for services that don't report prices, the program estimates the cost from the
tokens used.

For Polza.ai, enter the number of rubles per US dollar on the same page to see approximate USD
spending and balances. Until a rate is set, the program tracks tokens. Prompt caching uses
explicit cache markers for Claude and automatic caching for the other supported models.

If you don't want the program to store a Venice or OpenRouter key, set an environment variable
instead. The program reads it at startup and never saves it anywhere. Keys of other services are
not read from the environment, so one set for another program never pays for this one.

```powershell
[Environment]::SetEnvironmentVariable('VENICE_API_KEY', 'your-key-here', 'User')
[Environment]::SetEnvironmentVariable('OPENROUTER_API_KEY', 'your-key-here', 'User')
```

Variables are read only at startup, so restart the program after running these commands. A key
pasted on the settings page works right away.

**3. Start the program and send a message.** That's all the setup.

> Where to get a key, what it costs and how to limit spending: the program has a guide with
> screenshots in **Settings → About → Getting started**, five steps from sign-up to the first
> answer.
>
> The program finds new versions on GitHub and installs them, but only after checking the SHA-256
> checksum and, if your copy is signed, the publisher's signature. Before updating, it shows the
> release notes. The previous version is kept, and one button in **Settings → About** brings it
> back. Pre-releases come only if you turn on the beta channel.

---

## Safety

The model works on a real system, so it has limits, and they are on by default.

**Dangerous actions need your approval.** Registry changes, service management, installing and
removing software, firewall rules and disk cleanup run only after you agree, and the request says
exactly what will change. If you refuse, the model sees the refusal and looks for another way. The
chat's own tools go through the same checks as the agent's. Documents the AI makes are the one
thing it does without asking: a new document, picture or folder outside the Windows, program and
application-data folders, other users' profiles and network shares, and later changes to the
documents it made. Your own files, scripts and programs are still asked about, and nothing can
write into the program's own data folder.

**You decide how much it can do.** **Settings → Security** has four access modes: normal, ask
about everything, read only, and approve everything automatically. You can also turn off
individual tools; the model doesn't even see a tool that is off. When you approve an action, you
can allow the tool until the end of the reply or for the whole chat.

**You see what will happen.** For the agent levels you choose, the agent first looks around in
read-only mode and sends a plan for approval. Only the approved steps run without asking again.
When a script's commands support it, the request shows a `-WhatIf` dry run of the changes.
**Stop** ends running scripts and programs immediately.

**PowerShell is parsed, not guessed.** The program analyses each script's syntax tree. Only
scripts that just read run without asking, and the request lists what the script will change.

**A second model checks the intent.** A list of dangerous cmdlets shows what a command touches,
but not why it was written. A script that collects passwords and sends them away may not contain a
single suspicious cmdlet. So a separate guard model reads every agent step before it runs.

**Changes can be undone.** Before a change, the program saves the state of services, scheduled
tasks, startup entries and the affected registry keys, value by value. A rollback restores what
was changed and removes what was added, and shows you its plan first. Where rollback is not
possible (firewall rules, Windows features), the request says so.

**Everything is logged.** Every call that changes the system and every refusal goes into an audit
log: the chat, the arguments (without secrets), who allowed it and what the guard said. The log
stays when chats are deleted and can be exported to CSV and JSON.

**Some limits can't be lifted.** Deleting files through PowerShell or the file tool is forbidden.
Downloads come only from allowed domains. The current user can't be disabled, and the last
administrator can't be removed. Critical Windows processes and services can't be stopped. Browser
password stores, SSH keys, password managers and the Windows credential stores are never read.
BitLocker keys and passwords are never shown.

**The mouse has limits too.** The switch is off until you turn it on, because screenshots and
window text go to the provider of the agent's model. The agent never clicks or types in this
program's own windows, never types into a password field, a console, a terminal or the Run box,
never types or pastes a command line anywhere and never presses the keys that delete files in File
Explorer. Windows run as administrator, the sign-in screen and User Account Control prompts are
refused. Your request is your consent: in the normal mode clicks and keystrokes go without
questions, and the guard model checks each one against your own words, what was already done and
what is on the screen, and stops only what goes against your request or is unsafe. *Ask about everything* still asks before each one, and *Read only* allows
none. A task for later or a scheduled task takes the
mouse only after a 10-second countdown you can cancel, and a scheduled task needs its own switch,
sealed like commands for later.

**Spending has limits too.** You can set daily and monthly limits for the profile or for a single
key, and a cap per reply. The program warns you when spending gets close to a limit and asks
before going past it. Scheduled runs and tasks for later have their own cap and never ask.

**Tasks for later don't get a free pass.** A command set to run later is approved when it is set,
and *Approve everything automatically* never answers for it. It is sealed with a key only this
Windows account can read, so a command changed by hand or brought in from someone else's archive
doesn't run. Read-only mode and the hard limits still apply when it runs.

**Your key stays private.** On disk it is encrypted by Windows, or it stays in an environment
variable if you chose that. It is not in `appsettings.json`, never appears in a conversation, is
removed from crash reports, and is sent only to the provider it belongs to.

---

## Where your data lives

Everything is stored in `%APPDATA%\Amarin Admin AI`: conversations (attachments are in a folder
next to each chat), settings, drafts, recipes, scheduled tasks and tasks for later, interface
translations, your instructions (`instructions\*.md`, one file each) and Rosa's memory and diary
(`fox\`). Tasks for later are not included in the data archive. The program has no cloud and no
accounts.
Several people can share one computer: each profile has its own chats and settings, and a profile
can be locked with a password.

Conversations can be stored encrypted by Windows (**Settings → Security**), so only your Windows
account can read them. A profile with a password can lock itself after a few minutes of
inactivity, or when you ask.

All data can be exported to one archive and imported back, with an optional password: chats,
settings, spending for all time, recipes and scheduled tasks (they arrive turned off), Rosa's
memory and diary, and the password of a profile that the import creates. A single
chat can be saved as JSON or shared as a code you can send to someone. **Delete all data** erases
the current profile and starts it fresh.

Backups can run automatically, daily or weekly, into a folder you choose (keys are not included,
and backups are not encrypted). Old chats can be archived or deleted after a set number of days.
The **Data** page shows what takes up space and cleans up logs, old snapshots and exports.
Settings, profiles and keys keep a spare copy: if a file is damaged, it is set aside and the last
good copy is used.

---

## Working with Windows

A tray icon shows whether the program is answering or waiting for you, and the close button can
hide the window to the tray. A global shortcut (Win+Shift+A by default) shows or hides the window
from anywhere; two more start a chat with the clipboard text or a screenshot. The program can
start with Windows directly to the tray, adds **Ask Amarin** to the Explorer menu for files and
folders, and keeps recent chats in its taskbar jump list. Notifications appear as the program's
own card or as Windows notifications, whichever you choose. While tasks for later are waiting, a
task in Windows Task Scheduler starts the program at their due time and when you sign in; it is
removed when nothing is left to wait for.

---

## Appearance

About fifty palettes, dark and light, each shown as a card with a preview, among them Carbon, a
neutral graphite in the style of the ChatGPT desktop app, and the blue-black Onyx. On top of a palette
you can set your own accent colour and a background: a moving gradient or your own picture, with
the panels turning translucent over it. Interface scale from 80 to 250%, built-in fonts, chat
column width, and film grain over the window.

The interface is in Russian and English. With one button, a model translates it into any other
language, which then appears in the list next to the others. You can correct a machine
translation line by line, and your corrections are kept when you translate again.

Every button and switch has a name for screen readers, keyboard focus on buttons and switches is
drawn in the accent colour, Windows high contrast is applied automatically, and you can change the chat text size and
the code font.

---

## Building from source

You need the .NET 10 SDK and Windows.

```powershell
dotnet build "Amarin Admin AI/Amarin Admin AI.csproj"
```

```powershell
dotnet test Amarin.AdminAI.Tests/Amarin.AdminAI.Tests.csproj
```

There are more than three thousand tests. Some of them start real WPF and check the window, the
chat layout and the order in which popups close, without showing anything on screen.

The release build is a single self-contained file:

```powershell
dotnet publish "Amarin Admin AI/Amarin Admin AI.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o release/publish
```

Check the tools without a single API call (no key needed):

```powershell
& ".\Amarin Admin AI.exe" --smoke-tools
```

`--smoke-report <file>` writes the same run to a file as a Markdown table instead of a console
window. This is how CI runs it; tools whose Windows component is missing are marked `SKIP`.

Found a problem? **Report a problem** on the About page (or in the crash window) opens a GitHub
issue with the report filled in. Your profile path and user name are removed from it.

---

## License

[GNU General Public License v3.0](LICENSE.txt). You can use, modify and distribute it, as long as
derivative works stay under the same license. The program is provided "as is", without warranty.
