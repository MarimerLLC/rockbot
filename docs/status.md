---
title: Status
nav_order: 12
---

# Status

Phases 1 (the kernel), 2 (the bridge), 3 (operations: MCP tasks, questions and watches) and 4
(A2A, out and in) are done: see the [scorecard](scorecard.md) and the
[phase 4 plan](phase-4-plan.md). Phase 5 (side by side with RockBot, read-only on real
accounts) is under way: [phase 5 plan](phase-5-plan.md).
Version 1.0.0 is in preview.

## Releases

A release is a branch `release/v<version>` pushed from `main`, where `<version>` matches
`<Version>` in `Directory.Build.props` (bump that in a PR first). The `Release` workflow builds
and tests, pushes `ghcr.io/marimerllc/rockbot-{host,bridge,sandbox,web,ui}:<version>` and creates
the GitHub release `v<version>` (marked a pre-release when the version has a suffix such as
`-preview.1`). Point the `images:` of your kustomize overlay or `ROCKBOT_IMAGE_TAG` at it.
