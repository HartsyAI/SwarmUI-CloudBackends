# Download missing models in Generate

Use this on a private Swarm server with a trusted user and a RunPod Serverless endpoint that supports model preparation. The controller must already recognize the selected names. Run **Discover models** after changing the endpoint image or version so Swarm knows which features the worker supports.

## Controller settings

Set the following environment variables and restart Swarm.

| Setting | Value |
| --- | --- |
| `SWARM_CLOUD_MODEL_PREPARATION_USER` | Exact trusted user ID. This account needs RunPod Serverless and Cloud Backends Status permissions. |
| `SWARM_CLOUD_MODEL_PROVIDER_URL` | HTTPS base URL of your trusted provider, without credentials, query or fragment. |
| `SWARM_CLOUD_MODEL_PROVIDER_TOKEN` | Dedicated bearer token for the provider. Keep it on the controller. |
| `SWARMUI_PREPARE_TIMEOUT` | Optional preparation timeout in seconds on both the controller and worker. Default 600. |

Configure your worker's model source to accept transfers granted by the provider. Leave the provider settings unset to hide the switch. Never enable service-account preparation on a shared anonymous controller.

## Use the switch

In **Generate**, enable advanced options. Open **Swarm Internal** and check **Download Missing Models**. Automatic routing still prefers a free local GPU. To target RunPod, select **Cloud Backends** as the backend type and the desired card under **Exact Backend ID**. The option is off by default and is removed before forwarding requests to workers.

The provider receives selected model names and available file sizes and full-file hashes. It receives no prompt or image data. A different version or an unavailable file can prevent cloud routing. The controller keeps the real inventory and existing start limits. Model transfer and loading take billable time. Interrupting or timing out can require downloading the file again.

## Provider contract

The controller sends authenticated JSON POSTs to three paths under the base URL. Use a trusted, non-redirecting HTTPS endpoint. Authorize only exact files that may be shared with the worker. Enforce access again on start and expire abandoned grants.

1. `/resolve` accepts `{"files":[{"type":"Stable-Diffusion","name":"family/base.safetensors"}]}`. A file can also include a byte `size` and lowercase full-file `sha256`. Return `files` with both values populated for every selection. Match names exactly. A checkpoint may be returned as `Diffusion-Models` to select the correct worker directory. Other supported types are `LoRA` and `VAE`. Return a failure if any file cannot be supplied. This step must not start transfers.
2. `/start` accepts the verified `files` plus an opaque `id` of 32 lowercase hex characters. Authorize the worker's source for this ID and these exact files, then return `{"accepted":true}`. Handle retries idempotently. A worker fetches only files it needs. The ID is a temporary capability and must stay out of URLs and logs.
3. `/release` accepts `{"id":"…"}`. Revoke the grant and return a successful HTTP status, including for an already released ID. The controller calls this when preparation ends, including on errors.

For service clients using [CloudPrepareModels](../APIRoutes/CloudBackendsWebAPI.md#http-route-apicloudpreparemodels), the existing session registration takes precedence. No native provider grant is created for those requests.
