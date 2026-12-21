---
title: Notifications and location
nav_order: 6
---

# Push notifications

The bridge pushes to your phone through [ntfy](https://ntfy.sh): an approval waiting, a rule it
proposes, and what the agent sends with its `notify_user` tool. Set it up in
`config/bridge.json`; the token is a credential, so it stays with the bridge:

```json
"Push": { "Url": "https://ntfy.example.com", "Token": "tk_...", "Topic": "rockbot", "ApprovalTopic": "rockbot-approvals" }
```

Subscribe to the topics in the ntfy app. An approval's push names the call and the commands to
decide it; its arguments are left out unless you set `"IncludeArguments": true`, since the push
server sees what it carries. `notify_user` is limited to `NotifyPerHour` (default 20), and
scripts in the sandbox can't push. To try it with a local ntfy server instead of your own:

```bash
docker compose -f compose.yaml -f compose.ntfy.yaml up -d --build
curl -s "http://127.0.0.1:5298/rockbot/json?poll=1&since=all"
```

# Following your location

The agent's clock can follow you when you travel. The bridge reads your latest fix from an
[OwnTracks Recorder](https://github.com/owntracks/recorder) (the phone app posts to it; the
`rockbot-v1` branch's `docs/user-location.md` covers setting both up). Set it in
`config/bridge.json`:

```json
"Location": { "BaseUrl": "http://owntracks-recorder:8083", "User": "alice", "Device": "phone" }
```

`Device` may be left empty for the newest fix across your devices; `Username` and `Password` are
for a proxy with basic auth in front of the Recorder. Only your time zone, city and country leave
the bridge, never coordinates or a street address. The Host asks every `Kernel:LocationPollMinutes`
(default 5). With a fix newer than `Kernel:LocationMaxAgeHours` (default 72), the prompt's date
line names your city and current zone and message times are in that zone; `Kernel:HomeTimeZone`
stays your home zone (the daily spend cap counts home days). A schedule created with
`time_zone: local` fires in your current zone, so a repeating one moves when you travel; other
schedules keep the zone they were made in. With no `Location`, nothing changes.
