# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and the project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- `AssayOptions.HostGlobals`: the names a host gives every page it opens (an injected script, a web view's bridge object).
  `undefined-name` takes them as defined; other names are checked as before.

### Fixed
- A browser `Browser.LaunchAsync` started no longer outlives a process that is killed or crashes before it disposes the browser. On
  Windows a job object ends it (new dependency: ChildProcessGuard); on Linux and macOS a small `/bin/sh` watcher does.
- The profile such a process left in the temporary folder is removed: at once on Linux and macOS, by the next launch on Windows.

## [0.3.1] - 2026-12-17

### Fixed
- `missing-id` sees a lookup through the page's own helper — `const $ = id => document.getElementById(id)`, `function byId(id) { … }`,
  `s => document.querySelector(s)` — so an element a change removed while the code still looks it up is reported. A function that does
  anything else, or a name that is given another value, is not taken for one.
- `missing-id` counts `{ id: "x" }` in an object literal as an id the code may give, as pages with their own element builder write it.

## [0.3.0] - 2026-12-10

### Added
- `undefined-name` reports a name only the markup gives (an element id or `name` attribute) when it is read where a value is kept
  or shown — a field of an object literal, the right side of a property set, an operand of `+`, a part of a template literal —
  with `reason` `element`: the read finds the element itself, so `{ due: back }` stores an element (`{}` in JSON) instead of what
  was typed into it. Reads as the element (`back.value`, `show(box)`) are still not reported.
- Interaction steps (`AssayOptions.Steps`): press, fill, choose, Enter, reload and expect, on elements named as a person would name them
  (accessible name and role) or by selector. A step that cannot be done, a press nothing answers and an expectation that does not come
  true are `interaction` findings; the look checks run again on the screen the steps left, and what first shows there carries `afterStep`.
- «Must exist»: `PageStep.Expect` and `PageStep.ExpectText` ask for elements by selector, names and number, or for one of several texts.

### Fixed
- A page that opens a dialog (`alert`, `confirm`, `prompt`) no longer holds the run: it is answered, yes unless `AcceptDialogs` is false.

## [0.2.0] - 2026-11-28

### Added
- The static rules read handler attributes in the markup a script writes — an `on…` attribute inside a start tag held by a string
  or template literal (`innerHTML = `<button onclick="save()">``) — like those in the file: a function they call that is kept
  inside a closure or a module is reported as `not-global`, one defined nowhere as `undefined`.
- `read-before-set` carries `calledAt`, the line of the call the starting code made that led to the read (when there is one), so
  a repair can name the line to move.
- Releases are published to nuget.org by a workflow that runs when the declared version changes: it builds, tests and packs,
  hands the packages to the organization's central publisher, and tags the version once the publish succeeds.
- Every pushed branch and pull request is built and tested (`ci.yml`), so a topic branch carries a check result for its head
  before it is merged; it uploads nothing.

## [0.1.0] - 2026-11-21

### Added
- `PageAssay`, the first package: `Assayer.RunAsync` drives a page in a headless Chrome, Edge or Chromium over the Chrome DevTools
  Protocol (or an endpoint the caller owns) in every viewport and colour scheme, and reports uncaught errors, unhandled
  rejections, console errors, files that did not arrive, refused requests to other hosts, engine error text on screen, low text
  contrast, unnamed fields and sideways overflow.
- `Assayer.RunStatic`: the static rules over a page's source, with no browser — `syntax`, `undefined-name`, `missing-id`,
  `duplicate-id`, `outside-reference` and `read-before-set`.
- Comparing two versions of a page: every finding has a key that survives edits elsewhere in the file and is marked new, kept or
  gone.
