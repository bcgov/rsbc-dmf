using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Pssg.DocumentStorageAdapter;
using Renci.SshNet;
using Renci.SshNet.Messages;
using Rsbc.Dmf.BcMailAdapter.Controllers;
using Rsbc.Dmf.CaseManagement.Service;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using static Rsbc.Dmf.CaseManagement.Service.PdfDocument.Types;

namespace Rsbc.Interfaces
{
    /// <summary>
    /// SFEG Utils
    /// </summary>
    public class SftpUtils
    {

        private readonly CaseManager.CaseManagerClient _caseManagerClient;
        private readonly DocumentStorageAdapter.DocumentStorageAdapterClient _documentStorageAdapterClient;
        private readonly ILogger<SftpUtils> _logger;
        private IConfiguration _configuration { get; }

        /// <summary>
        /// SFEG Utils
        /// </summary>
        /// <param name="configuration"></param>
        /// <param name="caseManagerClient"></param>
        /// <param name="documentStorageAdapterClient"></param>
        public SftpUtils(IConfiguration configuration, CaseManager.CaseManagerClient caseManagerClient, DocumentStorageAdapter.DocumentStorageAdapterClient documentStorageAdapterClient, ILogger<SftpUtils> logger)
        {
            _configuration = configuration;
            _caseManagerClient = caseManagerClient;
            _documentStorageAdapterClient = documentStorageAdapterClient;
            _logger = logger;
        }



        private bool CheckScpSettings(string host, string username, string key)
        {
            return string.IsNullOrEmpty(host) ||
                string.IsNullOrEmpty(username) ||
                string.IsNullOrEmpty(key);
        }

        private ConnectionInfo GetConnectionInfo(string host, string username, string key)
        {
            // note - key must be in RSA format.  If your key is in OpenSSH format, use this to convert it:
            // ssh-keygen -p -P "" -N "" -m pem -f \path\to\key\file
            // (above command will overwrite your key file)

            byte[] keyData = Encoding.UTF8.GetBytes(key);

            PrivateKeyFile pkf = null;

            using (var privateKeyStream = new MemoryStream(keyData))
            {
                pkf = new PrivateKeyFile(privateKeyStream);
            }

            var connectionInfo = new ConnectionInfo(host,
                                    username,
                                    new PrivateKeyAuthenticationMethod(username, pkf));

            return connectionInfo;
        }

        private void SpiderFolder(SftpClient client, string folder)
        {
            var files = client.ListDirectory(folder);

            foreach (var file in files)
            {
                _logger.LogInformation(folder + "/" + file.Name);

                if (file.Attributes.IsDirectory && !file.Name.StartsWith("."))
                {
                    SpiderFolder(client, folder + "/" + file.Name);
                }
            }
        }


        /// <summary>
        /// Hangfire job to check for and send recent items in the queue
        /// </summary>

        public void CheckConnection()
        {
            _logger.LogInformation("Starting CheckConnection.");

            // Attempt to connect to a SCP server.

            string username = _configuration["SCP_USER"];
            string host = _configuration["SCP_HOST"];
            string key = _configuration["SCP_KEY"];

            if (CheckScpSettings(host, username, key))
            {
                _logger.LogInformation("No SCP configuration, skipping operation.");
            }
            else
            {
                var connectionInfo = GetConnectionInfo(host, username, key);

                using (var client = new SftpClient(connectionInfo))
                {
                    client.Connect();
                    _logger.LogInformation("Connected.");

                    string folder = _configuration["SCP_FOLDER"];

                    if (string.IsNullOrEmpty(folder))
                    {
                        folder = client.WorkingDirectory;
                    }

                    SpiderFolder(client, folder);

                }

            }
            _logger.LogInformation("End of CheckConnection.");

        }

        /// <summary>
        /// Send Documents To BcMail
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        public Dmf.BcMailAdapter.ResultStatusReply SendDocumentsToBcMail()
        {
            var result = new Dmf.BcMailAdapter.ResultStatusReply();
            int totalDocuments = 0;
            int successCount = 0;
            int failureCount = 0;
            int skipCount = 0;

            _logger.LogInformation("========== BC Mail Send Process Started ==========");
            try
            {
                //Step 1: 
                // call cms adpter to get the list of documents in "Send to BC Mail " Status
                var emptyRequest = new Rsbc.Dmf.CaseManagement.Service.EmptyRequest();
                _logger.LogInformation("Retrieving documents with 'SendToBCMail' status from CMS Adapter...");
                
                PdfDocumentReply documentsResponse = _caseManagerClient.GetPdfDocuments(emptyRequest);
                totalDocuments = documentsResponse.PdfDocuments.Count;

                _logger.LogInformation($"Retrieved {totalDocuments} document(s) ready for BC Mail processing");

                if (totalDocuments == 0)
                {
                    _logger.LogInformation("No documents to process. Exiting.");
                    _logger.LogInformation("========== BC Mail Send Process Completed ==========");
                    return result;
                }

                // Step 2:
                //Is the fileurl is same as the document url?
                //Get the actual pdf documents for the above list from document storage adapter

                int documentNumber = 0;
                foreach (var doc in documentsResponse.PdfDocuments)
                {
                    documentNumber++;
                    _logger.LogInformation($"\n--- Processing Document {documentNumber}/{totalDocuments} ---");
                    _logger.LogInformation($"Filename: {doc.Filename}");

                    try
                    {
                        // get document from s3
                        var s3request = new DownloadFileRequest()
                        {
                            // ServerRelativeUrl = doc.PdfDocumentId
                            // Are we storing the document url in pdfDocument 
                            ServerRelativeUrl = doc.ServerUrl,

                        };

                        if (doc.StatusCode == StatusCodeOptions.FailedToSend)
                        {
                            _caseManagerClient.UpdateDocumentStatus(new PdfDocument()
                            {
                                PdfDocumentId = doc.PdfDocumentId,
                                StatusCode = PdfDocument.Types.StatusCodeOptions.FailedToSend
                            });
                        }
                        else
                        {
                            _logger.LogInformation($"Downloading document from S3: {doc.ServerUrl}");
                            var fileResult = _documentStorageAdapterClient.DownloadFile(s3request);
                            if (fileResult.ResultStatus == Pssg.DocumentStorageAdapter.ResultStatus.Success)
                            {
                                _logger.LogInformation($"S3 Download successful. File size: {fileResult.Data.Length} bytes");

                                // Step 3
                                // After getting the documents put the files on the SFEG Directory

                                string username = _configuration["SCP_USER"];
                                string password = _configuration["SCP_PASS"];
                                string host = _configuration["SCP_HOST"];
                                string key = _configuration["SCP_KEY"];

                                // Check the folder and file name and confirm
                                string folder = _configuration["SCP_FOLDER"];

                                // verify file name
                                var filename = doc.Filename;

                                if (CheckScpSettings(host, username, key))
                                {
                                    _logger.LogError($"SFTP Configuration Error: Missing required SFTP settings (Host, User, or Key). Skipping document {doc.PdfDocumentId}");
                                    skipCount++;
                                }
                                else
                                {
                                    try
                                    {
                                        _logger.LogInformation($"Connecting to SFTP server: {host}");
                                        var connectionInfo = GetConnectionInfo(host, username, key);

                                        using (var client = new SftpClient(connectionInfo))
                                        {
                                            client.Connect();
                                            _logger.LogInformation($"SFTP Connection established to {host}");

                                            if (string.IsNullOrEmpty(folder))
                                            {
                                                folder = client.WorkingDirectory;
                                                _logger.LogInformation($"Using default SFTP working directory: {folder}");
                                            }
                                            else
                                            {
                                                _logger.LogInformation($"Using configured SFTP folder: {folder}");
                                            }

                                            var stream = new MemoryStream(fileResult.Data.ToByteArray());

                                            var filePath = Path.Combine(folder, filename);
                                            _logger.LogInformation($"Uploading to SFTP path: {filePath}");

                                            try
                                            {
                                                client.UploadFile(stream, filePath);
                                                _logger.LogInformation($"SFTP Upload successful for {filePath}");

                                                // Update the status to SENT
                                                _logger.LogInformation($"Updating document status to 'Sent' in CMS for Document: {doc.PdfDocumentId}");
                                                var pdfDocument = new PdfDocument()
                                                {
                                                    PdfDocumentId = doc.PdfDocumentId,
                                                    StatusCode = PdfDocument.Types.StatusCodeOptions.Sent
                                                };

                                                var statusUpdateResult = _caseManagerClient.UpdateDocumentStatus(pdfDocument);
                                                _logger.LogInformation($"Document status updated to 'Sent'");
                                                successCount++;
                                                _logger.LogInformation($"Document {documentNumber} processed successfully");
                                            }
                                            catch (Exception uploadEx)
                                            {
                                                // set the status to FailedToSend
                                                failureCount++;
                                                result.ResultStatus = Dmf.BcMailAdapter.ResultStatus.Fail;
                                                _logger.LogError(uploadEx, $"SFTP Upload Error for Document ID {doc.PdfDocumentId}, Filename: {filename}");
                                                _logger.LogInformation($"Updating document status to 'FailedToSend' in CMS due to upload error");

                                                try
                                                {
                                                    _caseManagerClient.UpdateDocumentStatus(new PdfDocument()
                                                    {
                                                        PdfDocumentId = doc.PdfDocumentId,
                                                        StatusCode = PdfDocument.Types.StatusCodeOptions.FailedToSend
                                                    });
                                                }
                                                catch (Exception statusEx)
                                                {
                                                    _logger.LogError(statusEx, $"Failed to update document status to 'FailedToSend' for Document ID: {doc.PdfDocumentId}");
                                                }
                                            }
                                        }
                                    }
                                    catch (Exception sftpConnEx)
                                    {
                                        failureCount++;
                                        result.ResultStatus = Dmf.BcMailAdapter.ResultStatus.Fail;
                                        _logger.LogError(sftpConnEx, $"SFTP Connection Error for Document ID {doc.PdfDocumentId}");
                                        _logger.LogInformation($"Updating document status to 'FailedToSend' in CMS due to connection error");

                                        try
                                        {
                                            _caseManagerClient.UpdateDocumentStatus(new PdfDocument()
                                            {
                                                PdfDocumentId = doc.PdfDocumentId,
                                                StatusCode = PdfDocument.Types.StatusCodeOptions.FailedToSend
                                            });
                                            _logger.LogInformation($"Document status updated to 'FailedToSend' (100000006) in CMS");
                                        }
                                        catch (Exception statusEx)
                                        {
                                            _logger.LogError(statusEx, $"Failed to update document status to 'FailedToSend' for Document ID: {doc.PdfDocumentId}");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                skipCount++;
                                _logger.LogError($"S3 Download Failed for Document ID: {doc.PdfDocumentId}");
                                _logger.LogError($"Download Result Status: {fileResult.ResultStatus}");
                                _logger.LogError($"Error Detail: {fileResult.ErrorDetail}");
                                _logger.LogInformation($"Document will not be uploaded. Status remains 'SendToBCMail'. Will retry on next scheduled job.");
                            }
                        }
                    }
                    catch (Exception docEx)
                    {
                        skipCount++;
                        _logger.LogError(docEx, $"Unexpected error processing Document ID {doc.PdfDocumentId}, Filename: {doc.Filename}");
                    }
                }
                 
                // Summary logging
                _logger.LogInformation($"\n========== BC Mail Send Process Summary ==========");
                _logger.LogInformation($"Total Documents Processed: {totalDocuments}");
                _logger.LogInformation($"Successfully Sent: {successCount}");
                _logger.LogInformation($"Failed to Send: {failureCount}");
                _logger.LogInformation($"Skipped: {skipCount}");
                _logger.LogInformation($"Process Status: {(failureCount == 0 ? "SUCCESS" : "COMPLETED WITH ERRORS")}");
                _logger.LogInformation("========== BC Mail Send Process Ended ==========\n");

                if (failureCount > 0 || skipCount > 0)
                {
                    result.ResultStatus = Dmf.BcMailAdapter.ResultStatus.Fail;
                }
                else
                {
                    result.ResultStatus = Dmf.BcMailAdapter.ResultStatus.Success;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Critical Error in BC Mail Send Process");
                _logger.LogInformation($"Process End Time: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} UTC");
                _logger.LogInformation("========== BC Mail Send Process Ended (CRITICAL ERROR) ==========\n");
                result.ResultStatus = Dmf.BcMailAdapter.ResultStatus.Fail;
            }

            return result;
        }
    }
}
