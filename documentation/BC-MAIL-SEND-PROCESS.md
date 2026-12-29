# Send Documents to BC Mail

The BC Mail send process transfers PDF documents from the DMF application to the BC Mail service by uploading them to a BC Mail SFTP location.

## Process overview

1. The Scheduler runs `SendToBcMail` from a Hangfire recurring job.
2. The Scheduler calls the BC Mail Adapter with `SendDocumentsToBcMail`.
3. The BC Mail Adapter calls the CMS Adapter to retrieve active PDF documents whose Dynamics status is `SendToBCMail`.
4. For each document, the adapter downloads the PDF from the document storage adapter using the document URL stored in CMS.
5. The adapter connects to the configured SFTP server and uploads the PDF to `SCP_FOLDER`.
6. After a successful upload, the adapter updates the PDF document status in CMS to `Sent`.
7. If SFTP or a document upload fails, the adapter updates the document status to `FailedToSend` and the document can be handled on a later run.

## Scheduling

The Hangfire job is registered in `scheduler/src/Rsbc.Dmf.Scheduler/Startup.cs`.

- Configuration: `Scheduler:SendToBcMail:Enabled`
- Schedule hour: `Scheduler:SendToBcMail:Hour`
- Default: enabled unless set to `false`
- Default run time: 10:00

The schedule can be changed with an application configuration value for `Scheduler:SendToBcMail:Hour`. It runs once per day at the configured hour.

## Document selection

The CMS Adapter selects PDF documents that meet both of these conditions:

- Dynamics `statuscode` is `SendToBCMail` (`100000002`)
- Dynamics `statecode` is active (`0`)

The filename generated for each document is:

```text
<driver licence number>-<sequence>-DMF.pdf
```

For example:

```text
1234567-1-DMF.pdf
```

The sequence is the position of the document in the result returned by CMS. If driver or case information is unavailable, the filename falls back to the result position followed by `-DMF.pdf`.

Each PDF must have an associated document URL and PDF document ID. Documents with missing required values are marked as `FailedToSend`.

## Document statuses

| Status | Dynamics value | Meaning |
| --- | ---: | --- |
| `SendToBCMail` | `100000002` | Queued for processing |
| `Sent` | `100000005` | Successfully uploaded to SFTP |
| `FailedToSend` | `100000006` | Upload or processing failed |

The gRPC status mapping uses `SendToBCMail`, `Sent`, and `FailedToSend` as the logical names.

## SFTP configuration

The BC Mail Adapter reads the following configuration values from the application environment:

| Name | Purpose |
| --- | --- |
| `SCP_HOST` | BC Mail SFTP host |
| `SCP_USER` | SFTP username |
| `SCP_KEY` | RSA private key in PEM format |
| `SCP_FOLDER` | Remote upload directory |

The private key must be in RSA/PEM format. An OpenSSH-format key can be converted locally with:

```sh
ssh-keygen -p -P "" -N "" -m pem -f /path/to/key
```

This command overwrites the key file, so make and protect a backup before converting it.

In OpenShift, these values are supplied by the `APP_NAME-secrets` Secret for the BC Mail Adapter. `SCP_KEY` is mounted through the `bcmail-ssh` Secret. `SCP_USER`, `SCP_HOST`, and `SCP_FOLDER` are also read from environment variables.

Never store private keys or credentials in source control. Keep the deployment values in OpenShift Secrets.

## Authentication

The adapter gRPC service is authorized except for token acquisition. When `JWT_TOKEN_KEY` is configured, set `JWT_VALID_ISSUER`, `JWT_VALID_AUDIENCE`, and the matching JWT secret.

- gRPC token endpoint: `GetToken`
- REST connection test: `GET /Documents/test`
- REST route authentication: JWT bearer authentication when `JWT_TOKEN_KEY` is configured

The REST connection test only checks that the adapter can connect to and list the configured SFTP folder. It does not send queued documents.

## Running or testing manually

### Scheduled run

Use the scheduler's Hangfire dashboard or trigger the recurring `SendToBcMail` job when an operational manual run is required.

### SFTP connection test

For the BC Mail Adapter deployment:

```sh
oc port-forward deployment/<bc-mail-adapter-deployment> 8088:8088
curl http://localhost:8088/Documents/test
```

The endpoint is intentionally limited to a connection and folder-list operation.

When testing outside a deployed environment, run only against a test SFTP destination and never use production documents or credentials.

## Operational monitoring

Monitor the application logs for these markers:

```text
========== BC Mail Send Process Started ==========
Retrieving documents with 'SendToBCMail' status
S3 Download successful
SFTP Connection established
SFTP Upload successful
Document status updated to 'Sent'
========== BC Mail Send Process Summary ==========
```

The summary reports:

- Total documents retrieved
- Successfully sent
- Failed to send
- Skipped
- Overall success or failure

For each failed SFTP connection or upload, the adapter logs the PDF document ID and attempts to update its status to `FailedToSend`.

## Failure and retry behavior

The Hangfire job has automatic retries disabled.

Documents behave as follows:

- A missing SFTP configuration skips the upload and leaves the document unprocessed.
- An S3 download failure leaves the document at `SendToBCMail` so the next run can retry it.
- An SFTP connection or upload failure changes the document status to `FailedToSend`.
- Documents whose status is already `FailedToSend` are not redownloaded or uploaded until their status is reset to `SendToBCMail`.
- Unexpected document-level errors are skipped and logged.

After correcting a failed condition, reset or requeue the affected document to `SendToBCMail` before the next scheduler run.

## Source locations

- Scheduler job: `scheduler/src/Rsbc.Dmf.Scheduler/ScheduledJobs.cs`
- Scheduler registration: `scheduler/src/Rsbc.Dmf.Scheduler/Startup.cs`
- gRPC service: `bcmail-adapter/src/Rsbc.Dmf.BcMailAdapter/Services/BcMailService.cs`
- SFTP and document workflow: `bcmail-adapter/src/Rsbc.Dmf.BcMailAdapter/SftpUtils.cs`
- Adapter API definition: `bcmail-adapter/src/Rsbc.Dmf.BcMailAdapter/Protos/bcmailAdapter.proto`
- OpenShift configuration: `bcmail-adapter/openshift/templates/bcmail-adapter.template.yml`
