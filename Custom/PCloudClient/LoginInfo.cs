namespace PCloudClient
{
  public class LoginInfo
  {
    public string Email { get; set; }
    public string Password { get; set; }

    /// <summary>Token from the last successful login, reused so pCloud does not ask to verify every start.</summary>
    public string AuthToken { get; set; }

    /// <summary>Stable identifier of this installation sent with password logins.</summary>
    public string DeviceId { get; set; }
  }
}