# CloudGameShare
This project demonstrates how a single physical GPU can be shared among multiple users by running GPU-accelerated games in isolated environments, enabling efficient resource utilization and scalable cloud gaming experiences.
The runtime image must start the game and streaming process from `GAMING_SESSION_ID`, `STEAM_APP_ID`, `GAME_RUNTIME`, and optional `PROTON_VERSION`. Its readiness endpoint defaults to `GET /ready` on port `8080` and should return success only when the game and streaming process are ready. The cluster must expose the configured GPU resource, which defaults to `nvidia.com/gpu`.

## Local Minikube GPU time-slicing

Apply the two-slot configuration to the `cloudgameshare-gpu` profile and connect it to Minikube's NVIDIA addon. Reapply the patches if the addon is reinstalled.

```powershell
kubectl --context cloudgameshare-gpu apply -f infra/kubernetes/nvidia-time-slicing.yaml
kubectl --context cloudgameshare-gpu patch daemonset nvidia-device-plugin-daemonset -n kube-system --type strategic --patch-file infra/kubernetes/nvidia-device-plugin.patch.yaml
```

On this Windows/WSL node, the plugin also needs DXCore from the node's `/usr/lib/x86_64-linux-gnu/libdxcore.so`. Apply the WSL patch for this node layout, then check that the node advertises `nvidia.com/gpu.shared` with capacity 2.

```powershell
kubectl --context cloudgameshare-gpu patch daemonset nvidia-device-plugin-daemonset -n kube-system --type strategic --patch-file infra/kubernetes/nvidia-device-plugin-wsl.patch.yaml
kubectl --context cloudgameshare-gpu rollout status daemonset/nvidia-device-plugin-daemonset -n kube-system
kubectl --context cloudgameshare-gpu describe node cloudgameshare-gpu
```

`infra/kubernetes/gpu-smoke-test.yaml` runs two CUDA containers requesting one shared slot each and includes their required WSL DXCore mount. Apply it, inspect logs for both `first-slot` and `second-slot`, then delete the test pod. Game pods on this WSL node also need DXCore library access. The smoke test verifies CUDA allocation and execution. The game runtime's graphics, video encoding, and streaming require separate verification.
