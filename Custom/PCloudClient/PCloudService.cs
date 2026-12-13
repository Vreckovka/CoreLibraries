using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Logger;
using PCloudClient.Api;
using PCloudClient.Domain;
using PCloudClient.JsonResponses;
using VCore;
using VCore.Standard;
using FileInfo = PCloudClient.Domain.FileInfo;

namespace PCloudClient
{
  public class PCloudService : IDisposable, IPCloudService
  {
    #region Fields

    private readonly string filePath;
    private readonly ILogger logger;
    private bool ssl;
    private string host;

    private LoginInfo credentials;

    #endregion

    #region Constructors

    private PCloudContext pCloudContextAuth;
    private PCloudContext pCloudContext;

    public PCloudService(string filePath, ILogger logger)
    {
      this.filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
      this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
      host = "eapi.pcloud.com";
      ssl = true;
    
    }

    #endregion

    #region Initilize

    public void Initilize()
    {
      credentials = GetLoginInfo();
    }

    #endregion

    #region GetLoginInfo

    public LoginInfo GetLoginInfo()
    {
      if (File.Exists(filePath))
      {
        var json = File.ReadAllText(filePath);

        return JsonSerializer.Deserialize<LoginInfo>(json);
      }

      return null;
    }

    #endregion

    #region Login verification code

    private static readonly HttpClient httpClient = new HttpClient();
    private readonly object credentialsFileLock = new object();
    private bool loginCodeDeclined;

    /// <summary>
    /// Shows the user that pCloud e-mailed a login verification code to the given address and returns the
    /// code they entered, or null if they cancelled. Without it, logins that need the code fail.
    /// </summary>
    public Func<string, Task<string>> LoginCodeProvider { get; set; }

    private async Task<string> RequestLoginCode(LoginInfo loginInfo)
    {
      // Do not e-mail a new code on every retry after the user dismissed the prompt.
      if (LoginCodeProvider == null || loginCodeDeclined)
        return null;

      try
      {
        await SendLoginCodeMail(loginInfo.Email);
      }
      catch (Exception ex)
      {
        // pCloud may already have e-mailed a code for this attempt; still let the user enter it.
        logger.Log(ex);
      }

      var code = await LoginCodeProvider(loginInfo.Email);

      if (string.IsNullOrWhiteSpace(code))
        loginCodeDeclined = true;

      return code;
    }

    /// <summary>Asks pCloud to e-mail the "Verify login attempt" code, as its web login does.</summary>
    private async Task SendLoginCodeMail(string email)
    {
      using var content = new FormUrlEncodedContent(new Dictionary<string, string>
      {
        ["email"] = email,
        ["language"] = "en"
      });

      using var response = await httpClient.PostAsync($"https://{host}/user/sendemailtfamail", content);
      response.EnsureSuccessStatusCode();

      using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      var root = json.RootElement;
      var result = root.TryGetProperty("result", out var resultElement) ? resultElement.GetInt32() : -1;

      if (result != 0)
      {
        var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
        throw new PCloudApiException(result, $"pCloud did not send the login verification e-mail, code {result}: {error}");
      }
    }

    private void SaveCredentials(LoginInfo loginInfo)
    {
      lock (credentialsFileLock)
      {
        StringHelper.EnsureDirectoryExists(filePath);
        File.WriteAllText(filePath, JsonSerializer.Serialize(loginInfo));
      }
    }

    #endregion

    #region ExecuteAction

    private async Task<TResult> ExecuteAction<TResult>
      (Func<Connection, TResult> action, bool permisionless = false)
    {
      try
      {
        PCloudContext context = null;

        if (!permisionless)
        {
          context = pCloudContextAuth ??= new PCloudContext(ssl, host, logger);

          // Retry a failed login on later calls instead of staying logged out until restart.
          if (!context.IsLoggedIn)
            await context.LoginAsync(credentials, RequestLoginCode, SaveCredentials);
        }
        else
        {
          if (pCloudContext == null)
          {
            pCloudContext = new PCloudContext(ssl, host, logger);

            await pCloudContext.OpenConnection();
          }

          context = pCloudContext;
        }

        var conn = context.Connection;

        if (context.IsLoggedIn || permisionless)
        {
          try
          {
            var result = action.Invoke(conn);

            if (result is Task task)
            {
              await task;
            }

            return result;
          }
          catch (Exception ex)
          {
            logger.Log(ex);
            pCloudContextAuth?.Dispose();
            pCloudContextAuth = null;
            return default;
          }
        }

        return default;
      }
      catch (Exception ex)
      {
        logger.Log(ex);
        pCloudContextAuth?.Dispose();
        pCloudContextAuth = null;
        return default;
      }
    }

    #endregion

    #region GetAudioLink

    public async Task<PublicLink> GetAudioLink(long id)
    {
      try
      {
        var task = await ExecuteAction(async (conn) =>
         {
           return await conn.GetAudioLink(id);
         });

        return task == null ? null : await task;
      }
      catch (Exception ex)
      {
        logger.Log(ex);
        pCloudContextAuth?.Dispose();
        pCloudContextAuth = null;
        throw;
      }
    }

    #endregion

    #region GetFileStats

    public async Task<PCloudResponse<Stats>> GetFileStats(long id)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return await conn.GetFileStats(id);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region GetFileLink

    public async Task<PublicLink> GetFileLink(long id)
    {
      var task = await ExecuteAction((conn) =>
      {
        return conn.GetFileLink(id);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region GetPublicLinks

    public AsyncProcess<List<KeyValuePair<long, PublicLink>>> GetPublicLinks(IEnumerable<long> ids, string actionName, CancellationToken cancellationToken = default)
    {
      var process = new AsyncProcess<List<KeyValuePair<long, PublicLink>>>();
      var idsList = ids.ToList();
      process.InternalProcessesCount = idsList.Count;

      process.Process = Task.Run(async () =>
      {
        var task = await ExecuteAction(async (conn) =>
        {
          var links = new List<KeyValuePair<long, PublicLink>>();

          try
          {
            foreach (var id in idsList)
            {
              cancellationToken.ThrowIfCancellationRequested();
              var link = await conn.GetPublicLink(actionName, id);

              process.ProcessedCount++;

              links.Add(new KeyValuePair<long, PublicLink>(id, link));
            }
          }
          catch (OperationCanceledException ex)
          {
          }

          return links;
        });

        return task == null ? null : await task;
      });

      return process;
    }

    #endregion

    #region GetAudioLinks

    public AsyncProcess<List<KeyValuePair<long, PublicLink>>> GetAudioLinks(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
      return GetPublicLinks(ids, "getaudiolink");
    }

    #endregion

    #region GetFileinks

    public AsyncProcess<List<KeyValuePair<long, PublicLink>>> GetFileLinks(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
      return GetPublicLinks(ids, "getfilelink");
    }

    #endregion

    #region IsUserLoggedIn

    public bool IsUserLoggedIn()
    {
      return File.Exists(filePath);
    }

    #endregion

    #region GetFilesAsync

    public async Task<IEnumerable<FileInfo>> GetFilesAsync(long folderId, bool recursive = false)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return await conn.getFiles(folderId, recursive);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region GetFoldersAsync

    public async Task<IEnumerable<FolderInfo>> GetFoldersAsync(long folderId)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return await conn.getFolders(folderId);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region SaveLoginInfo

    public void SaveLoginInfo(string email, string password)
    {
      var loginInfo = new LoginInfo()
      {
        Email = email,
        Password = password,
        // Keep the installation's identity so pCloud keeps recognizing it.
        DeviceId = credentials?.DeviceId
      };

      SaveCredentials(loginInfo);

      credentials = loginInfo;
      loginCodeDeclined = false;
    }

    #endregion

    #region GetFoldersAsync

    public async Task<FolderInfo> GetFolderInfo(long id, bool recursive = false, bool noFiles = false)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return await conn.listFolder(id, recursive, noFiles);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region ExistsFolderAsync

    public async Task<bool> ExistsFolderAsync(long id)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return (await conn.listFolder(id)) != null;
      });

      return task == null ? false : await task;
    }

    #endregion

    #region CreateFile

    public async Task<long?> CreateFile(string name, long parenId)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        using var empty = new MemoryStream();
        var file = await conn.uploadFile(parenId, name, empty);
        long? result = null;

        if (file.id > 0)
        {
          result = file.id;
        }

        return result;
      });

      return task == null ? null : await task;
    }

    #endregion

    #region WriteToFile

    public async Task<bool> WriteToFile(byte[] data, long id)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        using var ms = new MemoryStream(data, false);
        var file = await conn.GetFileInfo(id);
        await conn.uploadFile(file.parentFolderId, file.name, ms);

        return true;
      });

      return task == null ? false : await task;

    }

    #endregion

    #region CreateFileAndWrite

    public async Task<bool> CreateFileAndWrite(string name, byte[] data, long folderId)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        using var ms = new MemoryStream(data, false);
        await conn.uploadFile(folderId, name, ms);

        return true;
      });

      return task == null ? false : await task;
    }

    #endregion

    #region CreateUploadLink

    public async Task<bool> CreateUploadLink(long folderId, string comment)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        await conn.CreateUploadLink(folderId, comment);

        return true;
      });

      return task == null ? false : await task;
    }

    #endregion

    #region Uploadtolink

    public async Task<bool> Uploadtolink(string code, string fileName, byte[] data, bool permissionless = false)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        var memoryStream = new MemoryStream(data);

        await conn.uploadToLink(fileName, memoryStream, code, Authentication.GetDeviceInfo());

        return true;
      }, permissionless);

      return task == null ? false : await task;
    }

    #endregion

    #region UploadToLinkHttp
    public async Task UploadToLinkHttp(string code, string fileName, byte[] data)
    {
      if (string.IsNullOrWhiteSpace(fileName))
        throw new ArgumentException("File name can't be empty", "fileName");

      var methodName = "uploadtolink";
      var request = $"https://{host}/{methodName}?names=NamesParameter&code={code}&file={fileName}";

      HttpClient client = new HttpClient();
      HttpContent httpContent = new StreamContent(new MemoryStream(data));
      HttpResponseMessage responseMessage = await client.PostAsync(request, httpContent);

      string responseBody = await responseMessage.Content.ReadAsStringAsync();
    }


    #endregion

    #region ScrapePublicFolderItems

    public Task<PublicFolderLinkContentScrappedItem> ScrapePublicFolderItems(string folderLink)
    {
      return Task.Run(() =>
      {
        WebClient client = new WebClient();

        string downloadString = client.DownloadString(folderLink);
        var stringEnd = "      if (obLength(";

        var asd = downloadString.Split("publinkData")[1].Substring(3).Replace("if (obLength(", null).Trim()
          .Replace("};", "}");

        return JsonSerializer.Deserialize<PublicFolderLinkContentScrappedItem>(asd);
      });
    }

    #endregion

    #region CreateFolder

    public async Task<FolderInfo> CreateFolder(string name, long? parentId)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        return await conn.createFolder(name, parentId);
      });

      return task == null ? null : await task;
    }

    #endregion

    #region ReadFile

    public async Task<MemoryStream> ReadFile(long id)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        var fd = await conn.createFile(id, FileMode.Open, FileAccess.Read);

        var fileSize = await conn.getFileSize(fd);

        MemoryStream msRead = new MemoryStream();

        await conn.readFile(fd, msRead, fileSize.length);

        return msRead;
      });

      return task == null ? null : await task;
    }

    #endregion

    #region DeleteFile

    public async Task DeleteFile(long id)
    {
      var task = await ExecuteAction(async (conn) =>
      {
        await conn.deleteFile(id);
      });

      await task;
    }

    #endregion

    public void Dispose()
    {
      logger?.Dispose();
      pCloudContextAuth?.Dispose();
      pCloudContext?.Dispose();
    }
  }
}
