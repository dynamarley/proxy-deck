# Manual Account Priority Implementation Plan

> **For agentic workers:** Use executing-plans to implement this plan in place.

**Goal:** Toggle between existing weekly routing and a saved manual Codex order.

**Architecture:** Keep WeeklyPriority/SelectWeeklyAccount intact. Add a manual
ranking path and controller operation under existing lifecycle/refresh locks.
Use a WinForms dialog, tray menu, and compact panel switch.

**Tech Stack:** .NET Framework 4.8, C# 5, WinForms, Fleet management API.

**Spec:** ../specs/2026-11-28-account-priority-design.md (Approved clarification).

## Constraints

English app copy. Do not redeem credits, include Claude in routing, refresh
displayed quotas automatically, or change the user's account order by default.
Work in the provided checkout and install the verified build in the existing
installation. The user subsequently requested a feature branch and squash merge.

## Review focus

- Previously promoted accounts must not tie after changing selection.
- Disabling manual priority must immediately restore weekly sorting.
- Manual ranks must survive Fleet failover between maintenance polls.
- A failed save retains recoverable preferences and does not claim success.
- Canceled dialogs and roster reads preserve displayed quota snapshots.

## Tasks

1. Add ManualPriority/AccountOrder to Settings.cs and failing controller tests
   in Verification.cs for order vs weekly quota, failed/unavailable accounts,
   fallback ranks, recovery, OFF restoration, restart, and failed writes. Build
   and run --verify to observe the failure.
2. Implement manual routing, SetAccountPriorityAsync(bool, IEnumerable<string>)
   and local editor roster reads in Core.cs. Run --verify, asserting old pins
   are cleared and snapshot references/timestamps are preserved.
3. Add PriorityForm.cs and wire panel/menu in DeckForm.cs and Program.cs. Verify
   actual form/controller behavior and render dialog for layout inspection.
   Update README.
4. Run Package.ps1, --verify, --self-test, --integration-test and phone parser
   checks. Obtain independent read-only review and fix important findings.
   Install verified EXE with reversible backup, preserving proxy and Tailscale.

## Ledger

- User narrowed feature to manual override; reset-credit mode excluded.
- Implementation completed in the existing checkout; the user then authorized
  creating a branch, publishing a pull request, and squash merging after checks.
