# CloudGameShare

This project runs GPU-accelerated game sessions in isolated Kubernetes pods sharing a physical GPU.

Kubernetes manifests and local cluster scripts live in [CloudGameShareK8SManifests](../CloudGameShareK8SManifests/README.md), organized into `platform/`, `components/`, and `overlays/local/`. Follow its [local setup guide](../CloudGameShareK8SManifests/overlays/local/README.md) for GPU configuration, Steam storage, cluster permissions, and the session gateway. Application code, runtime images, Dockerfiles, and Docker Compose files remain here.

## Run the application locally

After starting the cluster helpers from the manifests repository, run from this application checkout:

```powershell
docker compose -f docker-compose.yml -f docker-compose.provisioning.yml up -d --build --wait
```

The provisioning profile reads the existing `.env` and self-contained kubeconfig. Keep helper logs, PID files, kubeconfigs, and the desktop password in the ignored `artifacts/local-provisioning` directory. Relocated cluster scripts still use this directory; pass their `-ApplicationPath` parameter if the application is not a sibling checkout.

## Session runtime and routing

The runtime image starts the game and streaming process using `GAMING_SESSION_ID`, `STEAM_APP_ID`, `GAME_RUNTIME`, and optional `PROTON_VERSION`. Its readiness endpoint defaults to `GET /ready` on port `8081` and succeeds when the game and streaming process are ready. The provisioner requests `nvidia.com/gpu.shared` by default.

**Play** resumes or creates a session, polls its status, and opens the `connectionUrl` once Ready. The provisioner dynamically creates that session's Pod, ClusterIP Service, and Ingress and removes the routes when the session ends. This application logic remains here; the static Kubernetes resources and cluster scripts are in the manifests repository.

The local routing settings in `.env` are:

```dotenv
SESSION_ROUTING_BASE_URL=http://sessions.localhost:18082
SESSION_INGRESS_CLASS=traefik
SELKIES_ENABLE_HTTPS=false
```

Each session receives a hostname such as `http://<session-id>.sessions.localhost:18082/`. Desktop authentication remains enabled; the local username is `ubuntu`, and the password is in `artifacts/local-provisioning/steam-desktop.password`. Steam account login is separate. No passwords appear in session URLs.

## Tests

Routing tests cover isolation, reconciliation, resource ownership, cleanup, and TLS configuration. With the local cluster and gateway running:

```powershell
$env:SESSION_TEST_KUBE_CONTEXT = 'cloudgameshare-gpu'
dotnet test tests/CloudGameShare.GamingSession.Tests
```

The live routing test uses two lightweight HTTP/WebSocket backends in a temporary namespace, without launching Steam or requesting GPU slots, then removes its resources. The MongoDB/RabbitMQ/Redis infrastructure test can also run through `docker-compose.tests.yml`.
