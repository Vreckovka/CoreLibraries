using System;

namespace PCloudClient
{
  /// <summary>A pCloud API call that completed with a non-zero result code.</summary>
  public class PCloudApiException : ApplicationException
  {
    public PCloudApiException(int result, string message) : base(message)
    {
      Result = result;
    }

    /// <summary>The pCloud result code, e.g. 1022 or 2000.</summary>
    public int Result { get; }
  }

  /// <summary>
  /// pCloud accepted the password but wants the "Verify login attempt" code it e-mails to the account.
  /// </summary>
  public class PCloudLoginCodeRequiredException : ApplicationException
  {
    public PCloudLoginCodeRequiredException(Exception inner) :
      base("pCloud requires the login verification code sent to the account e-mail.", inner)
    { }
  }
}
