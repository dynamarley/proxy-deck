# Account priority controls

Status: approved and implemented.

## Approved clarification

The user selected a manual-order override only. OFF retains existing weekly
quota routing, ON uses the saved account order. Reset rights are irrelevant to
selection and are never spent automatically.

Add a persistent ManualPriority boolean and AccountOrder credential ID list.
When enabled, rank usable Codex accounts in the saved order, followed by new
accounts in deterministic ID order. Skip unavailable/auth-failed/exhausted
accounts; when an earlier account recovers, it regains priority. Removed IDs
cannot block routing. OFF restores the existing weekly selector including its
ten-point stability rule, or ordinary Fleet routing if weekly routing is off.
Remove stale active priorities when changing selection. Save confirmed settings
only after successful API writes, preserve quota snapshots, and serialize changes
with background routing. Keep Claude explicit-only and preserve Auto Warm.

Expose a compact Manual priority switch and Edit order link in the tray panel
and an Account priority menu entry. Use an English dark dialog with Move up,
Move down, enable checkbox, Save, and Cancel. Read local account names without
upstream quota refresh or changes to the displayed snapshot. Save the order
while disabled so the user can toggle it without recreating it.

Discovered account identities are retained separately from quota snapshots so
ordering remains available while stopped and after restarting the app.
