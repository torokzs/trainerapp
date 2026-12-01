# TrainerApp: the training diary

## Overview
The calendar is the front door. A returning athlete sees the week first; an athlete without a plan sees their saved progress and one next action. The track illustration introduces the diary without pretending to show an athlete's route or performance.

## Colors
Use the tokens in `wwwroot/css/site.css`: warm paper (`--diary-paper`) around white reading surfaces; graphite (`--diary-ink`) for text, active navigation and primary actions. Coral (`--track`) marks the route forward. Green accompanies confirmed inputs and training metrics. Always pair status and workout colors with text.

## Typography
Use the device's system sans serif. Put the date, workout name and duration ahead of coaching prose. Use tabular figures for dates, loads and progress; keep full Hungarian labels rather than abbreviating them to fit an English layout.

## Layout
The desktop masthead follows the workflow. On narrow screens the menu opens below the brand and language controls. The setup cover sits beside the checklist at wide widths and becomes a short introduction above it on phones. A week switches from seven columns to a chronological list according to the calendar's available width. The season profile and AI commentary stay below the week.

## Components
The checklist highlights only the next actionable row; completed inputs remain editable. The planner uses labeled step buttons, native inputs and radio choices with reasons next to each method. In the calendar, today's date has both a label and a tint. Details expand in place so the athlete does not lose their week. Use the same mark and versioned stylesheet on standalone pages.
