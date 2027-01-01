# AgentTrail bounded synthetic hook baseline (RES-02, QA-03)

Reference: 3785d4ea62ca58b9ded853b2e4c3b99f12c02c97; Node v24.23.0; linux x64; 1 available CPUs; 1968 MiB host memory.

One isolated reference daemon at a time; sequential synthetic HTTP hook POST, 4 events per session, 3 fresh daemon repetitions; Linux RSS sampled before/after (not peak); no SSE clients, no browser, no real AI agents, no parallel load; status 200 is not durable acknowledgement; no comparative claim.

| Sessions | Repetitions | POSTs per run | Mean ingest ms | Mean model ms | Mean RSS after MiB |
|---:|---:|---:|---:|---:|---:|
| 1 | 3 | 4 | 14.059 | 1.959 | 63.918 |
| 5 | 3 | 20 | 22.891 | 1.819 | 64.165 |
| 10 | 3 | 40 | 31.808 | 1.519 | 64.221 |
| 50 | 3 | 200 | 106.462 | 2.126 | 67.260 |
| 100 | 3 | 400 | 162.143 | 2.143 | 73.211 |

15/15 runs passed, 1992 sequential synthetic HTTP POSTs. Individual latency quantiles and RSS samples in bounded-load-results.json; reproduction script bounded-load-smoke.mjs; log bounded-load.log. Not peak RSS or durable ACK, no concurrent agents, SSE subscribers, browser, or comparative product claim. Repeat against a qualified AgentRunAtlas implementation under equivalent load.
