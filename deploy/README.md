# Deploy (app server)

Run on your Mac from this folder, after building the two packages:

```bash
# backend package (no appsettings: the server keeps its own)
dotnet publish ../src/BrewForge.Api -c Release -r linux-x64 --self-contained false -o /tmp/publish
COPYFILE_DISABLE=1 tar -czf backend.tar.gz -C /tmp/publish --owner=0 --group=0 $(ls /tmp/publish | grep -v '^appsettings')
# frontend package, from BrewForge-Frontend: npm ci && npm run build
tar -czf frontend.tar.gz -C ../../BrewForge-Frontend/dist .

./deploy.sh            # backend + web, backed up, rolls back by itself if the new version does not answer
./deploy.sh backend    # backend only
./deploy.sh rollback   # back to the previous version
./deploy.sh log        # how the backend called the model server in the last hour
```

`ssh` asks for the app server's password itself; the scripts never store it.
The model server (`ml/serving`) is deployed separately with `sudo ./deploy.sh` on that machine.
