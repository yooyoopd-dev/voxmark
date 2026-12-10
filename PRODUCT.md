# Product

<!-- impeccable:product-schema 1 -->

## Platform

web
<!-- Windows 11 desktop (WPF, .NET 8). Not a web app; "web" is the nearest schema value — no iOS/Android design language applies. -->

## Users
- **Dedicated recorder** — a person at the meeting-room PC whose job is marking who speaks.
- **Participant-operator** — someone in the meeting who also marks, with attention split between the discussion and the app.
Both are confirmed primary users. In practice operators **use the mouse far more than the keyboard**, despite the keyboard-first design.

## Product Purpose
Record a whole meeting to one MP3 on one offline Windows PC, let one operator mark speaker turns, and output a Markdown of speaker segments (plus on-device transcript in the Full edition) to hand to an LLM for minutes. Success: every turn attributed to the right person, nothing lost.

## Positioning
Human-marked speaker turns on the audio's own timebase, fully offline, as one exe with no install — not automatic diarisation, not a cloud service.

## Operating Context
- Live meeting: operator watches tiles, waveform and transcript strip, clicks/taps on each handover.
- Mistakes happen live: wrong speaker picked, or a handover missed for a long stretch.
- After: Stop → Export → optional transcript review → Markdown to an LLM.
- Setup before each meeting; Settings once per PC (see CLAUDE.md "Settings vs. Setup").

## Capabilities and Constraints
- Lite and Full editions from one source; Lite has no recognition UI (compiled out).
- Recording never stops for any reason; UI failures must degrade, never stop capture.
- Recording screen height budget is fixed arithmetic (CLAUDE.md) — anything added above the grid is paid from the tiles.
- Markdown output is a contract; UI changes must not change it.
- Spec: docs/recorder-design-guide.html. Planned recognition work: docs/recognition-accuracy-plan.md (#27–#33).

## Product Principles
1. Recording integrity over everything.
2. Correcting a mistake must be as cheap as making a mark — mouse-first, one gesture where possible.
3. The meeting room is the scene: glanceable, low attention, no modals mid-meeting.
4. Show the truth (fallbacks, drops, gaps) rather than hiding it.

## Accessibility & Inclusion
No product-specific standard beyond existing rules: speaker colours ≥ 5:1 against their well, colour is a secondary cue to slot number and name. Keyboard paths stay, but mouse paths must be first-class.
