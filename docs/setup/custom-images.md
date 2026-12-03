# Custom worker images

The Hartsy worker images hold SwarmUI and one backend (ComfyUI or HartsyInference), and nothing else. A **custom image** is a worker image with the things you choose added to it: SwarmUI extensions, ComfyUI custom node packs, models, and the settings files an extension needs. You describe it in a short recipe, run a workflow on GitHub, and get an image under your own Docker Hub name that you use in place of the generic one.

## When you need one

A generic worker **silently ignores** settings from an extension it does not have. If you send a generation with a PostRender effect set and the worker has no PostRender, you get a plain image and no error. The same is true of a ComfyUI workflow that uses a custom node the worker does not have, and of models you cannot put on a volume (Vast.ai Serverless has none).

Two things to know before you start:

- **Install the same extension on your own SwarmUI too.** The copy on your SwarmUI adds the settings to the UI. The copy on the worker is what acts on them.
- **Only extensions that act on generation do anything on a worker.** Cloud Backends forwards generation requests. An extension that adds its own pages, a chat or a 3D tab (LLMAssistant, ThreeD, UI-only extensions) does nothing there.

## The ready-made one

The worker repository publishes one ready-made image, so you can try the idea before building your own:

| Image | Adds |
|---|---|
| `kalebbroo/swarmui-worker-runpod:2.0.0-comfyui-postrender` | The [PostRender](https://github.com/HellerCommaA/SwarmUI-PostRender) extension and the ProPost nodes it drives: film grain, vignette and LUTs. Install PostRender on your SwarmUI as well. |

Paste it as the container image where the guide for your provider asks for the worker image (for a RunPod endpoint, the template's container image; for a pod, the card's image field, where it is in the suggestions).

## Build your own

You need a GitHub account, a Docker Hub account, and about 20 minutes. Nothing is installed on your computer.

### Step 1: Fork the worker repository

Fork [SwarmUI-Worker-Base](https://github.com/HartsyAI/SwarmUI-Worker-Base) on GitHub.

### Step 2: Write a recipe

In your fork, copy one of the recipes in `kit/recipes/` to `kit/recipes/<your-name>.toml` and edit it. The file name and the recipe's `name` line must match. A recipe lists extensions, ComfyUI node packs, models and files, each pinned to an exact commit or hash. The full reference is in [kit/README.md](https://github.com/HartsyAI/SwarmUI-Worker-Base/blob/main/kit/README.md#recipe-reference).

The recipe's `backend` must be the backend of the worker image you build on: `comfyui` or `hartsyinference`.

### Step 3: Add your Docker Hub secrets

In your fork, open **Settings**, **Secrets and variables**, **Actions**, and add two repository secrets:

- `DOCKERHUB_USERNAME`: your Docker Hub user name.
- `DOCKERHUB_TOKEN`: a Docker Hub access token that can push. Create one under Account settings, Personal access tokens.

### Step 4: Run the workflow

Open the **Actions** tab, choose **Custom image**, press **Run workflow**, and fill in:

- **recipe**: your recipe's name, without `.toml`.
- **source_image**: the worker image to build on, for example `kalebbroo/swarmui-worker-runpod:2.0.0-comfyui` for RunPod or `kalebbroo/swarmui-worker-vast:1.0.0-comfyui` for Vast.ai.
- **target_tag**: where to push it, in your account, for example `yourname/swarmui-worker-runpod:my-image`.

The workflow builds the extensions, installs the node packs and models, starts SwarmUI once with everything in place, and checks that the image still starts the way its source image does. It pushes only if all of that passes. It refuses to replace a tag that already exists, so use a new tag for each change.

### Step 5: Use the tag

Put your tag where the generic image went. Your Docker Hub repository must be public: the kit does not set up registry logins.

## What is not checked

The workflow has no GPU. It proves the worker starts, every extension loads, every backend is up and the gateway holds. It does **not** generate an image. Generate once on a real GPU after the first build, and check the effect or node you added shows up in the result.

A Vast.ai-based custom image is built the same way as a RunPod one, but has not been run on a Vast.ai GPU.

## What the kit does not cover

- ComfyUI node packs that ship `install.py`, `install.sh` or `setup.py`, need system packages or download their own models at install time. The build stops and names the file.
- Loading extensions from a network volume at runtime. Extensions are part of the image.
- Private images and registries other than Docker Hub.
- Baked-in models together with a network volume: a worker with a volume attached does not see the models in the image, and says so in its log.

## If something goes wrong

- **The workflow stops at "Validate the recipe".** The message names the section and the rule. Every value is checked against a strict list, and an unknown key is an error.
- **A commit "cannot be fetched".** Use the full 40-character hash of a commit that exists on GitHub. A branch name or a short hash is refused.
- **The build says an extension "has 0 project files" or "exactly one is supported".** The extension has more than one `.csproj` at its top level. Ask its author, or use a fork with one.
- **The image works but the effect does nothing.** Check that the same extension is installed on your own SwarmUI, and that you set the extension's parameters in the generate tab.
