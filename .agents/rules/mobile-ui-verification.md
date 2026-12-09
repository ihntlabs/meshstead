# Mobile & Touch-First UI Guardrails

Apply these checks whenever designing, implementing, or reviewing interactive UI in `web/`:

- **No hover-only actions**: Never gate an interactive control solely behind `hover:` or `group-hover:` (e.g. `opacity-0 group-hover/...:opacity-100`). Every hover-revealed action must also be accessible on touch devices via `pointer-coarse:opacity-100` (with compact touch targets) and/or an explicit tap or long-press gesture.
- **Viewport-safe popovers on both alignments**: Any popover, reaction bar, or menu attached to chat messages or list items must handle both left-aligned and right-aligned (`mine`) anchors (`left-0` vs `right-0`), clamp to the viewport (`max-w-[calc(100vw-2rem)]`), and render as a bottom sheet or centered modal overlay on narrow screens (`< sm`) so nothing clips off-screen.
- **Mobile keyboard discipline**: Only auto-focus search or text inputs inside popovers/pickers when `(pointer: fine)` matches; never pop the virtual keyboard over a touch grid on open.
- **Verify beyond jsdom**: Treat Vitest + jsdom as logic verification only — it cannot catch hover invisibility, CSS overflow, or touch targets. For interactive UI changes, verify in a real browser (Playwright or browser tool) at both mobile touch (`~390x844`, `hasTouch: true`) and desktop (`1280x800`) viewports, confirming controls are visible without hover and opened overlays stay inside viewport bounds.
