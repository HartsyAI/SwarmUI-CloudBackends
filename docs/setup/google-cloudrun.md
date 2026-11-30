# Google Cloud Run GPU services

The card runs the Hartsy worker as a Cloud Run service with one GPU and one instance, then attaches it to SwarmUI. Start creates the service and Stop deletes it. Models come from a Cloud Storage bucket, so nothing is lost when the service goes.

> **Status:** Phase 4 is in review. Until its live GPU test is recorded in the PR, treat this guide as unverified. Three things in particular are still unconfirmed against the live API: see the end of this guide.

## 1. Google Cloud project

1. Use the same project as the Compute Engine setup, or create one, and link billing.
2. Enable the Cloud Run Admin API (`console.cloud.google.com/apis/library/run.googleapis.com`).

## 2. GPU quota

Cloud Run grants a small GPU quota automatically on the first deploy in each region. If a start fails with a quota error, request more under **IAM & Admin, Quotas**, filtering for the Cloud Run GPU metric in your region. Request the quota with zonal redundancy off (the card's default), which is granted more readily.

## 3. Service account

Use the service account from the Compute Engine guide, `swarmui-cloudbackends`, and add these roles:

- Cloud Run Admin (`roles/run.admin`)
- Service Account User, on itself (the service runs as this account)
- Storage Object Viewer, on the model bucket, when you use one
- For the bucket dropdown to list your buckets, a role that can list buckets. Storage Admin (`roles/storage.admin`) works. It is broader than needed, and a narrower role will replace it once the live test confirms one. If the list stays empty, type the bucket name instead.

Paste its JSON key into User Settings, API Keys, Google Cloud, as for Compute Engine.

## 4. Card settings

Turn on **Google Cloud Run** on the Cloud Backends card, then set:

- **Region.** Cloud Run GPUs are offered in only a few regions, such as us-central1 and europe-west4.
- **GPU.** `nvidia-l4` (24 GB, needs 4+ vCPU and 16+ GB) or `nvidia-rtx-pro-6000` (96 GB, needs 20+ vCPU and 80+ GB).
- **vCPU and Memory.** Set to at least the minimum for the GPU. The defaults (8 vCPU, 32 GB) suit an L4.
- **Model bucket.** Optional. Mounted read-only at `/models`. Its root must hold the contents of the `Models` folder.
- **Max Runtime.** A safety stop. Keep it on while testing.

## 5. Start, generate, stop

- **Start Instance** creates the service if needed and waits for it to be ready and for the worker to answer. A first start pulls the image, so allow several minutes.
- **Stop Instance** detaches the worker and deletes the service. Nothing is left running.

## Cost

Cloud Run bills the GPU, the vCPU and the memory while the instance runs, with instance-based billing (CPU not throttled). The card does not read prices yet, so it cannot show an hourly rate or apply **Max Spend**. Check Google's Cloud Run pricing before you start.

## Troubleshooting

- **"Cloud Run API is not enabled"**: enable it, using the link in the message.
- **"quota is exceeded"**: request Cloud Run GPU quota in the region (step 2).
- **"failed to start"**: the service's logs in the Cloud Run console show the container's error, usually the image or the bucket.
- **"already exists"**: another service with the same name is in the region. Rename the card's instance, or delete the old service.

## Unconfirmed against the live API

These three choices come from the Cloud Run documentation, but no live run has checked them yet. The Phase 4 GPU test confirms or corrects each one:

1. **Invoker IAM off.** The service is created with `invokerIamDisabled`, so the worker's own gateway token, not Google's sign-in, is the only check. If Google still requires sign-in, the attach fails with a 401 or 403.
2. **Startup probe length.** The probe allows about four minutes for the container to listen. A model load can take longer; if the service fails with a startup error, raise the probe in the code.
3. **Bucket mount options.** The bucket is mounted read-only as a volume. Whether it exposes the files the worker expects at `/models` is checked by the live test.
