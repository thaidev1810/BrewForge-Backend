# Performance checks (Review 2: NFR-02, NFR-05)

Two [k6](https://k6.io) scripts measure the performance targets committed at Review 2.
They are not part of `dotnet test` and are not run by CI: run them by hand against
staging (or a local API with seeded data) and copy the summary into Report 5, section 5.4.

| Script | NFR | Target | Writes data |
|---|---|---|---|
| `k6/nfr02-read-load.js` | NFR-02 | p95 of read endpoints ≤ 500 ms, 50 virtual users, 5 minutes | No (GET only) |
| `k6/nfr05-pos-import.js` | NFR-05 | import of a 20,000-line POS file ≤ 10 s | **Yes**: sales records |

## Install k6

- Windows: `winget install k6 --source winget`
- macOS: `brew install k6`
- Linux: see <https://grafana.com/docs/k6/latest/set-up/install-k6/>

## Run

Both scripts sign in with the seeded users (`branchmgr`, `rdmanager`, `trainer`, `trainee`);
`SEED_PASSWORD` is `Seed:DefaultPassword` of the server.

```bash
# NFR-02 – read load
k6 run -e BASE_URL=http://localhost:5113 -e SEED_PASSWORD=<seed password> tests/perf/k6/nfr02-read-load.js

# NFR-05 – one import of 20,000 lines (staging or local database only, never the shared demo server)
k6 run -e BASE_URL=http://localhost:5113 -e SEED_PASSWORD=<seed password> tests/perf/k6/nfr05-pos-import.js
```

Optional variables: `VUS` and `DURATION` (NFR-02), `LINES`, `BRANCH`, `DRINKS`, `USER_NAME` (NFR-05).

k6 exits with a non-zero code when a threshold is missed. Record for the report:

- NFR-02: `http_req_duration{kind:read}` p(95), `http_req_failed{kind:read}`, the number of requests, the date
  and the server (CPU, memory) used.
- NFR-05: the line printed by the script (`time=… ms accepted=… rejected=…`) and the date.

## Notes

- Run the API in Release (`dotnet run -c Release --project src/BrewForge.Api`) on a machine similar to staging;
  a debug build on a laptop is slower than production.
- Sign-in is done once per role in `setup()`: Argon2id makes sign-in deliberately expensive, and it is not a
  read endpoint. The access token lasts 15 minutes, longer than the 5-minute run.
- For NFR-05 the rows the server refuses (drink not live at the branch on that day) still go through the whole
  import, so the time covers all 20,000 lines.
