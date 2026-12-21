---
title: Servers that take and give files
parent: MCP servers
nav_order: 2
---

# Servers that take and give files

Some servers move files through their own staging endpoint (`POST /attachments`, then
`GET`/`DELETE /attachments/{id}`), as [OneDrive MCP](https://github.com/MarimerLLC/onedrive-mcp)
and Adjutant do. Give such a server `Files`, and the bridge moves the bytes between it and the
workspace, so they never pass through the model:

```json
"drive": {
  "Url": "http://onedrive-mcp:8080/mcp",
  "Headers": { "Authorization": "Bearer the server's key" },
  "Files": {
    "Uploads": { "upload_file": "files" },
    "Downloads": { "download_file": { "mode": "stash" } }
  }
}
```

- **Uploads**: an item of the named array argument may be `{"path": "results/q4.pdf"}`, a
  workspace path. When the call runs (after the user approves it, if it needs approval), the
  bridge reads the file and sends it inline as `base64Content` up to `InlineMaxBytes` (256 KiB),
  or stages it on the server and sends its `attachmentId`.
- **Downloads**: the bridge sets the given arguments on every call to the tool. A result that
  names an `attachmentId` is fetched, saved as `inbox/<id>/<name>`, and dropped from the server;
  the result says where (`savedTo`).
- Large files are streamed, never held whole; the sandbox takes files up to 300 MiB.

The bridge reaches the workspace through the sandbox's file API with a token of its own
(`ROCKBOT_SANDBOX_BRIDGE_TOKEN`), which can read any workspace file and write under `inbox/`
only: nothing else, and no commands. Without it, servers with `Files` work, but a call that
needs to move a file fails and says why.
