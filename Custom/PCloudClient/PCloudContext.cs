using System;
using System.Threading;
using System.Threading.Tasks;
using Logger;
using PCloudClient.Api;

namespace PCloudClient
{
  public class PCloudContext : IDisposable
  {
    private readonly ILogger logger;

    public PCloudContext(bool isSsl, string host, ILogger logger)
    {
      this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
      IsSsl = isSsl;
      Host = host;
    }

    public bool IsLoggedIn { get; private set; }
    public bool IsSsl { get; }
    public string Host { get; }
    public Connection Connection { get; private set; }

    #region LoginAsync


    private static readonly TimeSpan loginRetryDelay = TimeSpan.FromSeconds(30);
    private DateTime lastFailedLoginUtc = DateTime.MinValue;

    private SemaphoreSlim semaphoreSlim = new SemaphoreSlim(1, 1);

    /// <param name="requestLoginCode">Asks pCloud to e-mail the login verification code and returns the code the user entered, or null.</param>
    /// <param name="saveCredentials">Persists credentials after the auth token or device id changed.</param>
    public async Task<bool> LoginAsync(
      LoginInfo credentials,
      Func<LoginInfo, Task<string>> requestLoginCode = null,
      Action<LoginInfo> saveCredentials = null)
    {
      await semaphoreSlim.WaitAsync();
      try
      {
        // Back off after a failure so concurrent or repeated calls do not trip pCloud's login rate limit.
        if (credentials != null && Connection == null && DateTime.UtcNow - lastFailedLoginUtc >= loginRetryDelay)
        {
          // A saved token avoids a password login, which pCloud may answer with a new verification e-mail.
          if (!string.IsNullOrEmpty(credentials.AuthToken))
          {
            Connection = await Connection.open(IsSsl, Host, credentials.AuthToken);

            if (await Connection.verifyAuthToken())
            {
              IsLoggedIn = true;
              return IsLoggedIn;
            }

            Connection.Dispose();
            Connection = null;
            credentials.AuthToken = null;
            saveCredentials?.Invoke(credentials);
          }

          if (string.IsNullOrEmpty(credentials.DeviceId))
          {
            credentials.DeviceId = Guid.NewGuid().ToString("N");
            saveCredentials?.Invoke(credentials);
          }

          // Password logins go through the website's HTTPS login: only its login method accepts the
          // e-mailed verification code and can mark this installation as a trusted device.
          string token;

          try
          {
            token = await PCloudWebLogin.LoginAsync(Host, credentials.Email, credentials.Password, credentials.DeviceId, Authentication.deviceInfoString);
          }
          catch (PCloudLoginCodeRequiredException) when (requestLoginCode != null)
          {
            var code = (await requestLoginCode(credentials))?.Trim();

            if (string.IsNullOrEmpty(code))
              throw;

            await PCloudWebLogin.CheckLoginCodeAsync(Host, credentials.Email, code);

            token = await PCloudWebLogin.LoginAsync(Host, credentials.Email, credentials.Password, credentials.DeviceId, Authentication.deviceInfoString, code);
          }

          // Save the token first: it is what spares the user another code on the next start.
          credentials.AuthToken = token;
          saveCredentials?.Invoke(credentials);

          Connection = await Connection.open(IsSsl, Host, token);

          if (!await Connection.verifyAuthToken())
            throw new System.Security.Authentication.AuthenticationException("pCloud did not accept the token from its own login.");

          IsLoggedIn = true;
        }
      }
      catch (Exception ex)
      {
        logger.Log(ex);

        lastFailedLoginUtc = DateTime.UtcNow;
        Connection?.Dispose();
        Connection = null;
        IsLoggedIn = false;
      }
      finally
      {
        semaphoreSlim.Release();
      }

      return IsLoggedIn;
    }

    #endregion

    public async Task OpenConnection()
    {
      Connection = await Connection.open(IsSsl, Host);
    }

    #region Logout

    public async Task<bool> Logout()
    {
      if (Connection != null)
      {
        if (Connection.isDesynced)
          return false;

        await Connection.logout();
        Connection.Dispose();
      }

      Connection = null;
      IsLoggedIn = false;

      return true;
    }

    #endregion

    /// <summary>
    /// Closes the connection without logging out: a server-side logout would invalidate the saved
    /// auth token and force a new password login with another e-mailed verification code.
    /// </summary>
    public void Dispose()
    {
      Connection?.Dispose();
      Connection = null;
      IsLoggedIn = false;
    }
  }
}