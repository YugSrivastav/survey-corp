# Goal 01 — Build the Windows activity tracker and Today report

Work in `C:\Projects\Survey Corp`. Survey Corp is a working name. Implement this milestone through a runnable Windows release, including source, verification and launch instructions. Start by inspecting the workspace and toolchain. Preserve existing work. Keep project files here and keep personal activity data outside the repository.

## Why we're building this

We want a lightweight personal discipline companion that starts when the user signs in, quietly observes permitted laptop activity, and helps them follow through on their ambitions. The user can set a daily goal or share a longer ambition like becoming a good software engineer. The companion's three jobs are to observe, remind and motivate. The user stays in control. Everything runs locally and works offline.

The first release should answer one question accurately. **Where did my laptop time go today?** The owner should be able to open a black dashboard, see a real timeline, close it, keep working, and return later to find the report up to date.

## Build in this order

1. **Create the Windows app.** Use C#, .NET 11 stable, WPF and Microsoft.Data.Sqlite. Verify the latest compatible stable patches against official sources and record the versions used. Initial inspection found a dotnet runtime but no SDK on PATH. Recheck with `dotnet --list-sdks`. If needed, use Microsoft's official .NET 11 SDK installer in a workspace-local, git-ignored tools folder where permitted. If blocked, complete the source and document the exact prerequisite and any unverified steps. Keep the solution simple with a desktop project, independently testable time-accounting logic and tests.

2. **Make the app controllable.** On first launch explain exactly what is collected and where it stays. Wait for the user's opt-in before observing. Offer start at Windows sign-in as a visible, reversible setting. Run as the signed-in user with one instance. Provide a visible tray icon with current status, Open Today, Pause/Resume and Quit. Closing the window keeps the tracker running. Quit ends it. Preserve an explicit pause across restarts. Leave monitoring and auto-start choices to the owner on their machine.

3. **Record real time intervals.** Use Windows foreground changes, last-input time, session lock/unlock and sleep/resume signals. Prefer event notifications and inexpensive occasional checks. Store the foreground app name and elapsed time. Use a configurable no-input threshold, initially five minutes. Label this as an idle estimate because the user may be reading. Never classify productivity from app names or input frequency alone.

4. **Make the timeline reliable.** Store compact intervals in SQLite under the user's local application data folder. Save UTC timestamps and group by local calendar day. Close the previous interval when state changes. Count each second once. Sleep, lock, pause and excluded activity must never accrue to the foreground app. Periodically checkpoint so a crash cannot turn an overnight gap into work. Show known sleep or power-off time only when evidence supports it. Mark unexplained gaps as Untracked. Leave future time blank. Handle midnight, clock changes, restart and missing Windows events. Provide app exclusions and a way to delete local activity data. Discard app identity for excluded intervals.

5. **Build Today using the stored records.** Use a near-black background, readable type, restrained color and clear labels. Include the date, tracking status, total foreground time outside estimated idle periods, estimated idle time, a day timeline with a legend, and ranked app durations with horizontal bars. Show the remaining states and gaps so the elapsed day reconciles. Give a new user a clear empty state. Update the open dashboard as time passes. Stop refreshing charts while it is closed. Keep sample data in tests only.

6. **Publish and verify.** Produce a Windows Release build with a launchable EXE and all required dependencies. Prefer a self-contained publish for the current Windows architecture so the owner can launch it without a developer setup. Document any files that must travel with the EXE. Keep build outputs, tools and databases out of source control.

## Scope boundaries

This milestone uses only app identity, timing, input inactivity and session state. Keep window titles, URLs, screenshots, typed content and raw input events out of storage and logs. No camera, microphone, cloud processing, analytics, account, blocking or automatic control of other apps. Defer browser integration, screen analysis, coaching, scoring and all AI work. Do not download model weights or collect training data.

Keep observations separate from future interpretations. A browser interval is a fact. Whether it helped a goal is a later judgment that the user can correct. Make it possible to link future corrections to an interval without rewriting the original observation.

## How to demonstrate completion

- Build and run automated tests for switching apps, idle transitions, pause/resume, exclusion, lock, sleep, restart after a crash, overlapping events and crossing midnight. Include a deterministic ten-minute example with three minutes in an editor, two in a browser, one paused and four asleep. The report must show five foreground minutes and account for all ten minutes exactly once.
- Check the tray, single-instance behavior, saved settings, data deletion and offline launch. Use simulated events or an isolated test profile for verification. Document any live checks that still require the owner. Leave no background tracker or startup registration behind from development.
- Measure the Release build with the dashboard closed and open separately. Record measurement duration, machine, memory metric and average CPU. The long-term background targets are 10–30 MB RAM and below 0.5% average idle CPU. Report actual measurements, even if higher. If measurement is blocked, say so. Use evidence before introducing a second process or another programming language.
- Write a short README with build, run, publish, data location and verification instructions. Finish with the exact EXE path, what works, test results, measurements, limitations and a short walkthrough the owner can follow.

## Later product direction — context only

Future milestones add daily goals, long-term ambitions, browser context, selective in-memory screen analysis with immediate image disposal, and in-app questions when uncertain. A programming tutorial and entertainment on the same site may deserve different labels. If the user leaves a tutorial, choose a natural moment to ask whether they finished. Learn from corrections and which reminder tones help. Encourage breaks after sustained effort.

Today, Weekly and Monthly reports will eventually show productive hours, distractions, breaks, coaching counts and outcomes. The explainable LOCKED IN score will combine goal alignment, sustained focus, meaningful switching and confirmed progress. Only observed laptop activity contributes. Evaluate a small local model and task-specific fine-tuning in a later milestone using deliberately labeled examples and measured accuracy, resource use and false reminders. The owner has not selected a model yet.
