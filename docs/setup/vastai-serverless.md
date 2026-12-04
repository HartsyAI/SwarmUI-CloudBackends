# Vast.ai Serverless setup

This guide takes you from no Vast.ai account to generating images in SwarmUI on Vast.ai's serverless GPUs. Follow it top to bottom.

**How it works:** a Vast.ai **serverless endpoint** runs the Hartsy SwarmUI worker on GPUs from Vast's marketplace. When you generate in SwarmUI, Cloud Backends opens a session on a worker, sends the generation to it, and lets the session expire once you stop generating, so Vast scales the worker down. You pay per second only while a worker runs.

**The one big difference from RunPod:** Vast.ai serverless workers cannot attach a disk, so **your model has to be built into the worker image**. You can use a ready-made image with a model already in it, or build your own. If you want to switch between many models or LoRAs freely, [RunPod Serverless](runpod-serverless.md) (models on a network volume) is a better fit.

> Tip: every screenshot is full resolution. Click one to open it full size and zoom in.

## What you need

- SwarmUI with the Cloud Backends extension installed. See [Installation](../../README.md#installation).
- At least **$5 of Vast.ai credit**. Vast won't let you create a serverless endpoint with less.
- For your own model: [Docker](https://docs.docker.com/get-docker/) and a [Docker Hub](https://hub.docker.com/) account. Not needed if a ready-made image has the model you want.

## Step 1: Create a Vast.ai account and add credit

1. Go to [cloud.vast.ai](https://cloud.vast.ai/) and sign up.
2. Open **Billing** in the left menu and press **Add Credit**.

   ![Vast.ai Billing page with the Add Credit button highlighted](../images/vastai/billing.png)

3. Pick an amount ($10 is a good start; at least $5 is required for serverless), pick a payment method, and press **Add credit**.

   ![Add credits dialog, noting that serverless needs at least $5 of credit](../images/vastai/add-credit.png)

Also on the Billing page: turn on **Auto Top-Up** if you don't want your balance to run out. When it reaches zero, Vast stops your machines, and if it stays negative it eventually deletes your stored data.

## Step 2: Create a Vast.ai API key

1. Open **Keys** in the left menu, then the **API Keys** tab, and press **+ New**.

   ![Vast.ai Keys page, API Keys tab, with the New button highlighted](../images/vastai/keys.png)

2. Name it (for example `SwarmUI`), keep the default permissions, and press **Save**.

   ![Create API Key dialog with the name SwarmUI and the default permissions](../images/vastai/create-key.png)

3. Copy the key that's shown. Keep it safe: anyone who has it can spend your credit.

## Step 3: Put the key into SwarmUI

1. In SwarmUI, open **User ▸ User Info** and scroll to **API Keys**.

   ![SwarmUI User tab, User Info, API Keys section](../images/swarmui/user-info.png)

2. Paste the key into the **Vast.ai** row and press **Save**.

   ![SwarmUI API Keys table, Vast.ai row with the key box and Save button](../images/swarmui/apikey-vast.png)

Keys are per user: on a server with user accounts, each user saves their own key and is billed on their own Vast.ai account.

## Step 4: Choose the worker image

**Ready-made images** (your model already inside):

| Image | Model | Notes |
|---|---|---|
| `kalebbroo/swarmui-worker-vast:1.0.0-hartsyinference-krea2-turbo` | Krea 2 Turbo (fp8) with its text encoder and VAE | Generate with 8 steps, CFG 1, 1024x1024. Needs a 24 GB GPU and a 60 GB container disk. |

**Your own model:** build an image with your model inside and push it to your Docker Hub account. You need a computer with Docker, bash and Python 3. Clone the worker repo and describe your model in a bake list:

```bash
git clone https://github.com/HartsyAI/Vast-Worker-SwarmUI
cd Vast-Worker-SwarmUI
```

Create `bake/mymodel.txt` with one line per file: its path under `Models`, its sha256 (64 lowercase hex characters, shown on the file's page on Hugging Face or from `sha256sum`) and a direct `https://` download link, separated by spaces. A model with its own text encoder and VAE needs a line for each, because a worker cannot rely on downloading them later:

```
diffusion_models/my-model.safetensors  <sha256>  https://example.com/my-model.safetensors
```

Then bake it onto the worker image and push the result:

```bash
bash scripts/bake_image.sh kalebbroo/swarmui-worker-vast:1.0.0-hartsyinference mymodel <your-dockerhub-user>/swarmui-worker-vast:1.0.0-hartsyinference-mymodel
docker push <your-dockerhub-user>/swarmui-worker-vast:1.0.0-hartsyinference-mymodel
```

The model's link is recorded in the image's build history, so never use a link that carries a secret, such as a presigned URL. The [worker's README](https://github.com/HartsyAI/Vast-Worker-SwarmUI#images) has the details. The worker ignores the settings of SwarmUI extensions that are not in the image. To add extensions or node packs, or to build the image on GitHub without Docker on your computer, see [Custom worker images](custom-images.md).

## Step 5: Create a template

The template tells Vast which image to run and how.

1. Open **Templates** in the left menu and press **New**.
2. Fill in the top of the form:

   | Setting | Value |
   |---|---|
   | Template Name | Anything, for example `SwarmUI Worker (Krea 2 Turbo)` |
   | Image Path:Tag | Your image from Step 4 |
   | Docker Options | `-p 7801:7801 -p 8000:8000 -e WORKER_PORT=8000` (the Ports list fills in by itself) |

   ![New template form with the name, image and Docker options highlighted](../images/vastai/template-1.png)

3. Scroll down to **Select Launch Mode** and choose **Docker ENTRYPOINT**. The other modes replace the worker's own startup and it never starts.

   ![Launch mode with Docker ENTRYPOINT selected](../images/vastai/template-launch.png)

4. Scroll down to **Disk Space** and set **Container disk size** well above the image's size: `60` GB for the Krea 2 Turbo image, or well above the size of your own image. Vast's default of 8 GB is far too small, and a worker with too small a disk fails without saying why.
5. Press **Create**.

   ![Disk space set to 60 GB, and the Create button](../images/vastai/template-disk.png)

## Step 6: Create the serverless endpoint

1. Open **Serverless** in the left menu and press **Get Started** (or **+ Endpoint** if you already have endpoints). In the dialog, choose **Advanced setup**.
2. Set:

   | Setting | Value | Why |
   |---|---|---|
   | Endpoint Name | For example `swarmui-vast`. You'll enter this name in SwarmUI. | |
   | Minimum Workers | `0` | Anything above 0 keeps that many workers loaded and stopped, which bills for their storage. |
   | Max Workers | The most workers you want running at once, for example `2`. At least the **Max Workers** on the SwarmUI card. | |
   | Minimum Load | `0` | Anything above 0 keeps a worker running all the time, so the endpoint never scales to zero. Vast's default is 1. |
   | Target Utilization | `0.9` (the default) | |
   | Advanced ▸ Set the timeout for inactivity | On, `300` seconds | Lets the endpoint scale to zero after this many idle seconds. |

   ![Create Endpoint form with Minimum Workers 0, Max Workers 2, Minimum Load 0, and the inactivity timeout on at 300 seconds](../images/vastai/endpoint.png)

3. Press **Next**. Vast creates the endpoint and opens **Create Workergroup** for it.

## Step 7: Add a workergroup

A workergroup tells the endpoint which template to run, and on which GPUs.

1. Under **1. Select Template**, press **Change Template**, choose **My Templates**, and press the **▶** (Select template) button on your template from Step 5.

   ![Select Template dialog on My Templates, with the SwarmUI Worker template highlighted](../images/vastai/workergroup-template.png)

2. Under **2. Configure GPU Pool**, press **Filters** and set:

   | Filter | Value |
   |---|---|
   | Per GPU RAM | Minimum `24` GB for the Krea 2 Turbo image; `16` GB for smaller models. |
   | Min Cuda Version | `13.0` for the **HartsyInference** images (all the ready-made ones): their GPU kernels need a CUDA 13 driver. |

   The filters show as chips at the top of the panel, and the GPU list below updates to the machines Vast may recruit.

3. Press **Create**.

   ![Create Workergroup page with the template, the Filters button, the CUDA and GPU RAM filter chips, and the Create button highlighted](../images/vastai/workergroup.png)

Your endpoint now shows on the **Serverless** page. Its name is what SwarmUI needs. To add a workergroup later, use **+ Workergroup** on the endpoint.

![Serverless page showing the swarmui-vast endpoint and its + Workergroup button](../images/vastai/endpoint-list.png)

To change the template later, edit the workergroup on this page. Saving a template from the **Templates** page makes a new copy, which the workergroup doesn't use.

## Step 8: Add the Cloud Backends card in SwarmUI

1. In SwarmUI, open **Server ▸ Backends**, turn on **Show Advanced**, and press **Cloud Backends**. (If you already have a Cloud Backends card, press **✎** on it instead.)

   ![Add new backend row with Show Advanced on and the Cloud Backends button highlighted](../images/swarmui/add-backend.png)

2. Tick the checkbox at the right of the **Vast.ai Serverless** header, open the section, and set:

   | Setting | Value |
   |---|---|
   | Endpoint | Your endpoint from Step 6. With your API key saved, it's a dropdown of your endpoints; otherwise type the endpoint's **name** (not a number). |
   | Max Workers | How many workers SwarmUI may run at once. The list stops at the endpoint's own Max Workers. |
   | Idle Shutdown | How long a worker waits with nothing to do before it's let go. `2 minutes` is a good default. |

3. Press **Save** at the top of the card. **Save before anything else.** Discover models and Validate only use the saved settings, so a ticked checkbox or an endpoint you typed does nothing until you press Save. Press Save again after every change, including turning the Vast.ai Serverless section on or off. The card restarts after a save: its status shows **running** within a few seconds, and only then do Discover models and Validate work.

![Cloud Backends card with the Vast.ai Serverless section open, showing its settings and the Discover models, Validate and Refresh buttons](../images/swarmui/vast-serverless-card.png)

## Step 9: Discover models, then validate

Do these two in this order, once the card shows **running** (Step 8, step 3).

1. Press **Discover models** in the Vast.ai Serverless section. It starts a worker (billed until it goes idle), reads its model list, and adds it to yours.
2. Press **Validate**. It checks your endpoint's settings, and warns about the ones that would keep workers running or billing, such as Minimum Load above 0 or no inactivity timeout. Validate is free.

If either button shows an error, the table at the end of this guide lists each message and its fix.

## Step 10: Generate

SwarmUI only lets you pick models it knows about. If the model isn't in your local model list, you already pressed **Discover models** in Step 9. Then pick the model and generate.

- **The first generation waits for a worker to start.** The first time a machine runs your image it has to download it, which can take several minutes for a large image. Later starts are faster.
- **The Workers line** in the section shows each running worker, with a **Stop** button.
- **After the Idle Shutdown time with no generation, the worker is let go**, and Vast scales it down after the inactivity timeout.

## What it costs

| What | When you pay |
|---|---|
| Serverless workers | Per second, while a worker runs, at the machine's marketplace price. |
| Stopped workers | A little for their disk, if Minimum Workers is above 0. Keep it at 0. |
| The endpoint itself | Nothing. |

## If something goes wrong

| Problem | What to do |
|---|---|
| "Serverless requires a credit balance of at least $5" | Add credit (Step 1). |
| **Discover models** says "No serverless cloud backends are available for your user" | The card is not saved and running. Tick the Vast.ai Serverless checkbox, press **Save** on the card, wait for **running**, then press Discover models again. The same message appears when the section is off in the saved card, or the key is not saved. |
| **Discover models** says "Endpoint ID is not configured" | Pick your endpoint in the **Endpoint** box, press **Save**, then Discover models again. |
| **Discover models** says "Vast.ai has no serverless endpoint named ..." | The endpoint name is wrong or belongs to a different account. The message lists the endpoints your key can see; pick one, then Save. |
| **Discover models** or **Validate** says "still starting" | The card is restarting after a save. Wait a few seconds for **running**, then try again. |
| **Validate** says "You have no running serverless backend under this card" | Discover models has not started a worker. Fix Discover's error first, then Validate. |
| Validate says the API key was rejected | Check the key under **User ▸ User Info ▸ API Keys**, or create a new one. |
| "No Vast.ai worker became available" | No machine matched your workergroup in time. Loosen the GPU filter, or raise **Startup Timeout** (under **Advanced** on the card) while a new image downloads. |
| Workers start and fail without a clear error | Raise the template's container disk size (Step 5), and check the launch mode is Docker ENTRYPOINT. |
| Workers keep running after you stop | Check **Minimum Load** is `0` and the inactivity timeout is on (Step 6). |

More fixes are in the [README's troubleshooting section](../../README.md#troubleshooting).
