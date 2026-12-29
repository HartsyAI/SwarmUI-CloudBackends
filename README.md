# SwarmUI Cloud Backends

Run your [SwarmUI](https://github.com/mcmonkeyprojects/SwarmUI) generations on cloud GPUs from RunPod and Vast.ai. Add one backend, generate as usual, and SwarmUI starts a cloud GPU when it needs one, adds more when you are busy, and shuts them down when you stop. On serverless you pay per second while a worker runs, including its short idle wait before it shuts down; a pod or an instance bills from Start to Stop.

By Hartsy. MIT licensed.

Set `SWARM_CLOUD_REQUIRE_INVENTORY=1` to restrict automatic serverless routing to discovered checkpoints. Run Discover models before routing. After restart, strict mode trusts a saved listing only for the same reported worker image and endpoint version. Rediscover after changing a mount or its contents, changing the image behind a tag, or when the provider cannot report the revision.

### Optional worker model preparation

On a private controller with a dedicated service account, set `SWARM_CLOUD_MODEL_PREPARATION_USER` to that account's exact Swarm user ID to enable [per-session model preparation](docs/APIRoutes/CloudBackendsWebAPI.md#http-route-apicloudpreparemodels). Leave it unset on shared anonymous installations. This requires a compatible RunPod Serverless worker and a service that can populate its cache. The controller must already recognize the model names.

For native **Generate**, configure a [model provider](docs/setup/model-provider.md) and enable **Advanced → Swarm Internal → Download Missing Models** for the request. It starts off. The provider verifies the selected checkpoint, LoRAs and VAE before a new RunPod Serverless lease can start. The worker downloads only missing files, checks them, then continues generation. GPU time during downloads is billable.

Only a registered batch can use its specified files to qualify for a worker, including in strict inventory mode. The worker confirms the files before generation. They stay out of saved endpoint listings. Normal permissions and worker limits apply.

### Optional serverless limits

Set `SWARM_CLOUD_MAX_WORKERS` for concurrent reservations and `SWARM_CLOUD_MAX_STARTS_PER_HOUR` or `SWARM_CLOUD_MAX_STARTS_PER_DAY` for rolling start limits. Each Swarm process shares its limits across providers, cards, owners and discovery. An unset limit is unlimited. Zero or malformed values disable new reservations. Existing workers remain available.

Start attempts count even when cancelled or unsuccessful. A busy fleet that cannot reserve a slot consumes no start. Counters reset on restart. Keep provider caps in place as these controls cannot enforce a monetary budget or coordinate separate processes.

## Providers

| Provider | What it is | Billing | Best for |
|---|---|---|---|
| **RunPod Serverless** | Workers that start on demand and shut down when idle. Scales out automatically. | Per second while a worker runs | Most people. Bursty or occasional use, models on a network volume. |
| **Vast.ai Serverless** | The same on Vast.ai's marketplace. The model is baked into your worker image. | Per second while a worker runs | Cheaper GPUs, when you are happy to build an image with your model in it. |
| **RunPod GPU Pods** | A whole GPU machine you start and stop from the card. | Per hour while running | Long sessions, or when you want the machine to stay warm. |
| **Vast.ai Instances** | The same on Vast.ai. | Per hour while running | Long sessions at marketplace prices. |

## Requirements

- SwarmUI (current release).
- An account with RunPod and/or Vast.ai, with credit.
- For serverless: an endpoint running the Hartsy worker image. The [setup guides](#quick-start) walk you through it.
  - RunPod: [`kalebbroo/swarmui-worker-runpod`](https://github.com/HartsyAI/RunPod-Worker-SwarmUI)
  - Vast.ai: an image built from [`kalebbroo/swarmui-worker-vast`](https://github.com/HartsyAI/Vast-Worker-SwarmUI)

## Installation

In SwarmUI, open **Server ▸ Extensions**, find **Cloud Backends**, and install it. When it says to restart, press **Restart Now** at the top of the Extensions tab; SwarmUI rebuilds and loads it.

To install by hand instead, clone this repository into `SwarmUI/src/Extensions/` and restart SwarmUI.

## Quick start

1. **Set up a provider.** Follow the step-by-step guide for the one you want. Each guide starts from a brand new account and ends with your first generation:

   | Guide | What you set up |
   |---|---|
   | [RunPod Serverless](docs/setup/runpod-serverless.md) | Account, API key, a network volume with your models, and a serverless endpoint. |
   | [RunPod GPU Pods](docs/setup/runpod-pods.md) | Account, API key, and a network volume. The card creates and starts the pod for you. |
   | [Vast.ai Serverless](docs/setup/vastai-serverless.md) | Account, API key, a worker image with your model in it, and a serverless endpoint. |
   | [Vast.ai Instances](docs/setup/vastai-instances.md) | Account and API key. The card rents and starts the instance for you. |

2. **Save your API key in SwarmUI.** Open **User ▸ User Info** and scroll to **API Keys**. Paste your RunPod and/or Vast.ai key into its row and press **Save**. Keys are per user: each user's cloud usage runs on, and is billed to, their own key.

   ![SwarmUI User tab, User Info, API Keys section](docs/images/swarmui/user-info.png)

   ![The RunPod row in the API Keys table, with the key box and Save button](docs/images/swarmui/apikey-runpod.png)

   ![The Vast.ai row in the API Keys table, with the key box and Save button](docs/images/swarmui/apikey-vast.png)

3. **Add the card.** Open **Server ▸ Backends**, turn on **Show Advanced**, and press **Cloud Backends**.

   ![Add new backend row with Show Advanced on and the Cloud Backends button highlighted](docs/images/swarmui/add-backend.png)

4. **Fill in a section.** The card has one collapsible section per provider, each with a **Setup guide** link in its header. Turn on the ones you set up, fill them in as the guide says, and press **Save** at the top of the card. To change settings later, press **✎** on the card, edit, and press **Save** again.

   <img src="docs/images/swarmui/card-collapsed.png" width="450" alt="Cloud Backends card with its four provider sections collapsed, each with a Setup guide link">

   For example, the RunPod Serverless section, with its endpoint, Max Workers and Idle Shutdown settings, and its **Discover models**, **Validate** and **Refresh** buttons:

   <img src="docs/images/swarmui/runpod-serverless-card.png" width="550" alt="Cloud Backends card with the RunPod Serverless section open: Endpoint, Max Workers and Idle Shutdown, then Discover models, Validate and Refresh">

5. **Generate.** That's it.

Saving the card never starts or bills anything by itself. Serverless workers start only when a generation needs one; pods and instances start only when you press **Start**.

## How generation is routed

- **Local first.** If you have a local GPU backend that is free and has the model, it takes the generation. The cloud is used when your local backends are busy, or do not have the model.
- **A worker starts when needed.** The first cloud generation starts a worker (a cold start takes from under a minute with a warm worker to a few minutes from scratch). Later generations go straight to the running worker.
- **More workers under load.** If every running worker is busy and another generation arrives, another worker starts, up to **Max Workers**. If a busy worker frees up first, it takes the generation instead.
- **Workers shut down when idle.** After **Idle Shutdown** with no generation, a worker shuts down and stops billing. The next generation starts one again.

## Models

SwarmUI only offers models it knows about. There are two ways a cloud endpoint's models become known:

- **You have the model locally** (for example, the same files as on your RunPod volume). Pick it and generate; the first cloud generation also teaches SwarmUI every other model the endpoint has.
- **You don't.** Press **Discover models** in the serverless section once. It starts a worker (billed until it goes idle), reads its model list, and adds those models to your model list.

Either way the list is remembered per user and endpoint, across restarts. Use the `CloudClearModelCache` API route if you change what is on the endpoint.

## Provider settings

Every setting on the card has a **?** next to it that explains it. Each section works the same way:

- **Dropdowns come from your account.** Once your API key is saved, the Endpoint, Pod, Instance, GPU, Template, Network Volume and Data Center fields list what your account has, with prices. Without a key they stay plain text boxes.
- **Advanced holds the rest.** Settings only a custom setup needs sit under a collapsed **Advanced** group at the bottom of each section: a template, extra disk, the SwarmUI port, and the startup timeout.
- **Delete On Stop** (pods and instances) is on by default. Stop then deletes a machine the card created, so nothing keeps billing afterwards. A pod or instance you picked yourself is only ever paused.
- **Failsafes** stop a pod or instance you forgot about. Max Runtime and Max Spend default to 4 hours and $10; **Off** turns either one off.
- **Keep Running On Shutdown** (RunPod GPU Pods, Advanced) is off by default. When it is on, restarting or updating SwarmUI leaves the pod running instead of stopping it, and the card reattaches to it when SwarmUI comes back: the pod's status, Stop and both failsafes work again, and Max Runtime keeps counting from the pod's first start. A pod that stopped while SwarmUI was down is still cleaned up. Saving or deleting the card stops the pod as before.

<img src="docs/images/swarmui/runpod-pods-advanced.png" width="550" alt="RunPod GPU Pods section with its Advanced group open: template, GPU count, pod volume, volume mount path, SwarmUI port and startup timeout">

The setup guides walk through the settings that matter, in order:

- [RunPod Serverless](docs/setup/runpod-serverless.md): the endpoint, Max Workers and Idle Shutdown.
- [RunPod GPU Pods](docs/setup/runpod-pods.md): the image, GPU, network volume, Delete On Stop, the failsafes, and the Start and Stop buttons.
- [Vast.ai Serverless](docs/setup/vastai-serverless.md): the worker image, template, endpoint (Min Load 0, an inactivity timeout) and workergroup.
- [Vast.ai Instances](docs/setup/vastai-instances.md): the image, GPU, disk, network volume, the failsafes, and the Start and Stop buttons.

**Already running the version 1 RunPod image (`kalebbroo/swarmui-runpod`)?** It keeps working, in single-worker compatibility mode: one worker at a time, kept alive with keepalive jobs as before, and without an access token on the worker. Move the endpoint to `kalebbroo/swarmui-worker-runpod` when you want scaling and a secured worker; your network volume works with both.

## Keeping costs under control

- Serverless workers shut down after **Idle Shutdown**; nothing keeps one running unless you are generating.
- If SwarmUI stops unexpectedly, RunPod workers still shut themselves down when idle, and Vast.ai sessions expire on their own.
- A pod kept alive with **Keep Running On Shutdown** bills while SwarmUI is down; its Max Runtime and Max Spend failsafes resume when the card reattaches.
- The card shows a warning when a pod or instance created by Cloud Backends (under any name) is running but not attached to any card, for example after SwarmUI stopped uncleanly. Stop it from there.
- The **Workers** list in each serverless section shows every running worker, with a **Stop** button.
- **Validate** catches endpoint settings that would keep workers running or billing (Vast.ai Min Load, missing inactivity timeout, execution timeouts).

## Security

- Every worker, pod and instance only accepts requests carrying its access token. Serverless workers get a new token for each lease, which stops working the moment the worker is released; pods and instances get a per-user token the card manages.
- Vast.ai connections use TLS verified against Vast.ai's root certificate.
- Your provider API keys, and pod and instance tokens, are stored by SwarmUI in `Data/Users.ldb`. Protect that directory.
- Each user's cloud backends run on their own API key and only accept their own generations.

## Permissions

| Permission | Allows |
|---|---|
| Use RunPod Serverless | Generating on RunPod Serverless workers. |
| Use RunPod GPU Pods | Starting, stopping and generating on RunPod pods. |
| Use Vast.ai | Generating on Vast.ai Serverless workers. |
| Use Vast.ai Instances | Starting, stopping and generating on Vast.ai instances. |
| Cloud Backends Status/Refresh | Viewing workers and status, discovering models, validating, and stopping workers and orphans. |

All default to power users. Adding the Cloud Backends card itself needs SwarmUI's normal backend permissions.

## API

Everything the card does is available through SwarmUI's API. See [docs/APIRoutes/CloudBackendsWebAPI.md](docs/APIRoutes/CloudBackendsWebAPI.md) for every route, its parameters and its responses.

## Limitations

- **Endpoint settings are shared by all users of one card; API keys are per user.** A RunPod endpoint belongs to one account, so only that account's user can use a RunPod Serverless section. For Vast.ai, every user needs their own endpoint with the same name. On a multi-user server, give each user their own card, or use pods and instances.
- **The model list is shared across users** of the same server (SwarmUI's model list has no per-user view). Generation itself is per user.
- **Editing the card restarts it**, which releases every user's running workers. Serverless workers start again on next use; a pod or an instance is stopped or deleted and stays that way until you press Start.
- **Stopping a generation stops every generation on that worker**, because they share one session on the worker.
- **Extensions and custom nodes are not on the worker.** The worker images hold SwarmUI and one backend. A worker ignores the settings of an extension it does not have, silently, and extensions or ComfyUI custom nodes on your network volume are not loaded. To use them you need a custom worker image: see [Custom worker images](docs/setup/custom-images.md).
- **Files SwarmUI downloads on a worker are lost.** Anything a worker downloads while it runs (a model's text encoder or VAE fetched on first use, a model you download through SwarmUI) goes to the worker's temporary storage, not to your volume, and is gone when the worker stops. Put everything a model needs on the volume.
- **Opening a worker's address in a browser gives `401`.** Every request needs the worker's token in an `Authorization: Bearer` header, which the card sends for you. Plain HTTP generation through RunPod's proxy is also cut off after about 100 seconds; the card generates over WebSockets, so it is not affected.

## Troubleshooting

| Message | What to do |
|---|---|
| `RunPod rejected the API key` / `Vast.ai rejected the API key` | Check the key in User Settings ▸ API Keys. |
| `RunPod endpoint '...' was not found` | Check the Endpoint ID, and that the endpoint belongs to your account. |
| `The RunPod worker image is too old` | The endpoint runs an image that is neither the version 1 nor the version 2 worker. Point it at `kalebbroo/swarmui-worker-runpod` 2.0.0 or later. |
| `...version 1 worker image, which supports one worker at a time` | The version 1 image can hold only one worker. Move the endpoint to `kalebbroo/swarmui-worker-runpod` to run more. |
| `No RunPod worker picked up the lease` / `No Vast.ai worker became available` | The provider had no GPU for you in time. Check the endpoint's max workers and GPU choices, or raise Startup Timeout. |
| `worker ... is running SwarmUI with no backend configured` | The worker image is not a Hartsy worker image, or is broken. |
| `The image '...' was not found on Docker Hub` | The tag does not exist, usually a typo or a version that was never released. Validate (serverless) or Start (pods and instances) checks public Docker Hub images and stops on a definite "no such tag". Private images, other registries and an unreachable Docker Hub are not checked and never block anything. |
| A warning in the log such as `The worker's model folder ... holds no model files` | The worker reports what it found on its volume when a lease starts: no volume, an empty model folder, a volume it could not use, or models baked into its image hidden by a volume. The same text is in the `models_notice` field of `CloudListWorkers`. |
| `RunPod worker refused the lease: This worker's SwarmUI backend failed to start: ...` / `Vast.ai lease failed (503): ...This worker's SwarmUI backend failed to start...` | The worker's generation backend could not start. The usual cause is a host driver that is too old: the HartsyInference images need NVIDIA driver 580 (CUDA 13.0 or newer), the ComfyUI images driver 570 (CUDA 12.8). Set the RunPod endpoint's allowed CUDA versions, or the Vast.ai Min Cuda Version, to match. |
| `worker ... refused its lease token` | The worker was released (idle, or stopped). The next generation starts a new one. |
| A model is missing from the list | Press **Discover models**, or clear the remembered list with `CloudClearModelCache` if the endpoint's models changed. |
| Workers keep running after you stop | Press **Validate**; on Vast.ai, check Min Load is 0 and an Inactivity Timeout is set. |

For more detail, run SwarmUI with `--loglevel debug` and look for lines tagged `[RunPodServerless]`, `[VastAI]` or `[CloudBackends]`.

## For developers

How it works inside: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Tests: `dotnet test src/Extensions/SwarmUI-CloudBackends/Tests` after building SwarmUI.

## License

MIT, see [LICENSE](LICENSE).
