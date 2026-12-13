using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace PCloudClient
{
  /// <summary>
  /// Password login over pCloud's HTTPS JSON API, following the same calls as its website.
  /// pCloud may answer a password login with 1022 and a "Verify login attempt" e-mail; that login
  /// can only be finished by the <c>login</c> method with the e-mailed code, not by <c>userinfo</c>.
  /// </summary>
  public static class PCloudWebLogin
  {
    /// <summary>pCloud result code for a login that needs the e-mailed verification code.</summary>
    public const int LoginCodeRequiredResult = 1022;

    /// <summary>pCloud result code for a wrong verification code.</summary>
    public const int InvalidCodeResult = 2012;

    // pCloud's DEVICE_OS.Web; the website sends it with every login call.
    private const string OsWeb = "4";

    // One year: keep the token alive between occasional uses so the code is not needed again.
    private const string TokenLifetimeSeconds = "31536000";

    private static readonly HttpClient httpClient = new HttpClient();

    /// <summary>Logs in with the password and returns an auth token usable on the binary API.</summary>
    /// <param name="emailCode">The code from the "Verify login attempt" e-mail, after a login threw <see cref="PCloudLoginCodeRequiredException"/>.</param>
    /// <exception cref="PCloudLoginCodeRequiredException">pCloud wants the e-mailed verification code.</exception>
    public static async Task<string> LoginAsync(string host, string email, string password, string deviceId, string device, string emailCode = null)
    {
      var form = new Dictionary<string, string>
      {
        ["username"] = email,
        ["password"] = password,
        ["getauth"] = "1",
        ["logout"] = "1",
        ["device"] = device ?? "VPlayer",
        ["deviceid"] = deviceId,
        ["language"] = "en",
        ["os"] = OsWeb,
        ["osversion"] = "0.0.0",
        ["authexpire"] = TokenLifetimeSeconds,
        ["authinactiveexpire"] = TokenLifetimeSeconds
      };

      if (!string.IsNullOrEmpty(emailCode))
      {
        form["emailtfacode"] = emailCode;
        form["code"] = emailCode;
        // Ask pCloud to remember this installation so later password logins skip the code.
        form["trusted"] = "1";
        form["trustdevice"] = "1";
      }

      var response = await PostAsync(host, "login", form);
      var result = GetResult(response);

      if (result == LoginCodeRequiredResult && string.IsNullOrEmpty(emailCode))
        throw new PCloudLoginCodeRequiredException(CreateError(response, "login"));

      if (result != 0)
        throw CreateError(response, "login");

      if (response.TryGetProperty("auth", out var auth) && auth.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(auth.GetString()))
        return auth.GetString();

      throw new PCloudApiException(result, "pCloud login succeeded but returned no auth token.");
    }

    /// <summary>Asks pCloud to e-mail the "Verify login attempt" code, as its website does.</summary>
    public static async Task SendLoginCodeMailAsync(string host, string email)
    {
      var form = new Dictionary<string, string>
      {
        ["email"] = email,
        ["language"] = "en",
        ["os"] = OsWeb
      };

      // The website prepares the login for the address before requesting the e-mail.
      await PostAsync(host, "user/preparelogin", form);

      var response = await PostAsync(host, "user/sendemailtfamail", form);
      var result = GetResult(response);

      // 2360: the account lives in another region; pCloud still handles the e-mail.
      if (result != 0 && result != 2360)
        throw CreateError(response, "user/sendemailtfamail");
    }

    /// <summary>Checks the e-mailed code before the login uses it.</summary>
    /// <exception cref="PCloudApiException">Result <see cref="InvalidCodeResult"/> for a wrong code.</exception>
    public static async Task CheckLoginCodeAsync(string host, string email, string code)
    {
      var response = await PostAsync(host, "user/checkemailtfacode", new Dictionary<string, string>
      {
        ["email"] = email,
        ["code"] = code
      });

      var result = GetResult(response);

      // 1000/1022 come back for codes that are only accepted by the following login call.
      if (result != 0 && result != 1000 && result != LoginCodeRequiredResult)
        throw CreateError(response, "user/checkemailtfacode");
    }

    private static async Task<JsonElement> PostAsync(string host, string method, Dictionary<string, string> form)
    {
      using var content = new FormUrlEncodedContent(form);
      using var response = await httpClient.PostAsync($"https://{host}/{method}", content);
      response.EnsureSuccessStatusCode();

      using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      return json.RootElement.Clone();
    }

    private static int GetResult(JsonElement response)
    {
      return response.TryGetProperty("result", out var result) && result.TryGetInt32(out var value) ? value : -1;
    }

    private static PCloudApiException CreateError(JsonElement response, string method)
    {
      var result = GetResult(response);
      var error = response.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;

      return new PCloudApiException(result, $"pCloud {method} failed, code {result}: {error}");
    }
  }
}
