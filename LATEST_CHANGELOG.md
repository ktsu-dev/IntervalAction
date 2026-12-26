## v1.9.0 (minor)

Changes since v1.8.0:

- Merge remote-tracking branch 'origin/main' into claude/continue-on-exception-100 (Claude)
- Add OnException and ContinueOnException so a failed run need not end polling [minor] (Claude)
- Wait on a finished task without a thread-pool hop [patch] (Claude)
- Set the synchronous-run marker through a static helper (Claude)
- Wait for the run in StopAsync from a task a synchronous action started [patch] (Claude)
- Wait for an earlier stop's cancellation callbacks in StopAsync [patch] (Claude)
- Explain the expected cancellation in the restart test's catch (Claude)
- Drop a cancellation failure that lands after a restart [patch] (Claude)
- Reject Start() options with neither Action nor AsyncAction set [patch] (Claude)
- ci: call the shared Update SDKs workflow instead of the inline script (#116) (matt-edmondson)

