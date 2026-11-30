# Google Compute Engine GPU VMs

The card rents a Google Compute Engine GPU VM, runs the Hartsy worker on it, and attaches it to SwarmUI as a backend. You pay Google while the VM runs.

> **Status:** Phase 2 is in review. Until its live GPU test is recorded in the PR, treat this guide as unverified.

## 1. Google Cloud project

1. Create a project at [console.cloud.google.com](https://console.cloud.google.com).
2. Link a billing account. The free trial cannot use GPUs; upgrade the account first.
3. Enable the Compute Engine API (`console.cloud.google.com/apis/library/compute.googleapis.com`).

## 2. GPU quota

New projects start with no GPU quota. Request it before you start a VM:

1. Open **IAM & Admin, Quotas** and filter for `GPUS_ALL_REGIONS`. Request 1 or more.
2. Filter for the GPU you want, for example `NVIDIA_L4_GPUS` in your region, and request 1 or more.
3. For Spot VMs, also request `PREEMPTIBLE_NVIDIA_L4_GPUS`.

Quota requests can be denied for new projects. If so, try a single region, or ask Google support.

## 3. Service account and key

1. Open **IAM & Admin, Service Accounts** and create an account, for example `swarmui-cloudbackends`.
2. Give it these roles:
   - Compute Instance Admin (v1)
   - Compute Security Admin (creates the firewall rule)
   - Storage Object Viewer, on the model bucket, when you use one
   - For the bucket dropdown to list your buckets, a role that can list buckets. Storage Admin (`roles/storage.admin`) works. It is broader than needed, and a narrower role will replace it once the live test confirms one. If the list stays empty, type the bucket name instead.
3. Open the account, then **Keys, Add key, Create new key, JSON**. Download the file.

Google blocks creating these keys in organizations created since May 2024 unless an admin exempts your project. A personal Google account is not affected.

## 4. Paste the key

Open SwarmUI's **User Settings, API Keys, Google Cloud** and paste the whole JSON file. Keep it private: anyone with the file can run VMs on your bill.

## 5. Card settings

Turn on **Google Compute Engine** on the Cloud Backends card, then set:

- **Region and Zone.** Leave Zone blank to try every zone in the region that has the GPU.
- **Machine.** `g2-standard-8` is one NVIDIA L4 (24 GB). `g4-standard-48` is one RTX PRO 6000 (96 GB).
- **Image.** The Hartsy worker. It is pinned to an edge build until a versioned tag is published.
- **Model bucket.** Optional. A Cloud Storage bucket with your models, mounted read-only on the VM. Blank uses the models inside the image.
- **Model disk.** Optional. A persistent disk that holds the models and survives the VM being deleted. It is created on first start in one zone, which pins the VM to that zone. The first start copies the models from the bucket, when both are set. Keep Running On Shutdown leaves the VM up between SwarmUI restarts.
- **Allowed sources.** Which addresses may reach the worker port. The default `0.0.0.0/0` opens it to the internet, and the worker token travels over plain HTTP. Narrow it to your own address, such as `203.0.113.7/32`, when you can.
- **Max Runtime.** A safety stop after this many minutes. Keep it on while testing.

## 6. Start, generate, stop

- **Start Instance** creates the VM if needed, starts it if it is stopped, and waits for the worker. A first boot pulls the image and can take several minutes.
- **Stop Instance** detaches the worker. With **Delete On Stop** on, it deletes the VM and its boot disk, so nothing keeps billing. With it off, the VM stops and its disk keeps a small charge.

## Cost

The card does not read prices yet, so it cannot show an hourly rate or apply **Max Spend**. Check the rate in Google's pricing calculator before you start. Max Runtime is the working safety stop for now.

## Troubleshooting

- **"Compute Engine API is not enabled"**: enable it, using the link in the message.
- **"quota is exceeded"**: request GPU quota (step 2).
- **"no free capacity"** in every zone: try later, pick another region, or another machine type.
- **"nothing accepted a connection on port 7801"**: the firewall rule `swarmui-cloudbackends-7801` does not allow your address. Check **Allowed sources**.
- **Start times out**: open the VM in the Google Cloud console and read its serial port output. The boot script logs there.
