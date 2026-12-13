using System;
using System.Reflection;
using System.Security.Authentication;
using System.Threading.Tasks;
using PCloudClient.Protocol;

namespace PCloudClient.Api
{
	/// <summary>RPCs related to authentication</summary>
	public static class Authentication
	{
		static Authentication()
    {
      deviceInfoString = GetDeviceInfo();
    }

    public static string GetDeviceInfo()
    {
      Assembly ass = Assembly.GetEntryAssembly();
      var apa = ass.GetCustomAttribute<AssemblyProductAttribute>();
      if( null != apa )
        return $"{ apa.Product }, { ass.GetName().Version }";
      else
        return ass.FullName;
    }

		/// <summary>Apparently, their web interface shows that data for live sessions. Good idea to set into something more descriptive before using the library.</summary>
		public static string deviceInfoString;

		static async Task<string> getDigest( this Connection conn )
		{
			var request = new RequestBuilder( "getdigest" );
			var response = await conn.send( request );
			return (string)response[ "digest" ];
		}

		/// <summary>pCloud result code for a login that needs the e-mailed "Verify login attempt" code.</summary>
		public const int LoginCodeRequiredResult = 1022;

		/// <summary>Login with e-mail and password</summary>
		/// <param name="deviceId">Stable identifier of this installation, so pCloud can recognize it on later logins.</param>
		/// <param name="emailCode">The verification code pCloud e-mailed after a login answered 1022.</param>
		/// <exception cref="PCloudLoginCodeRequiredException">pCloud wants the e-mailed verification code.</exception>
		public static async Task login( this Connection conn, string email, string password, string deviceId = null, string emailCode = null )
		{
			if( conn.isAuthenticated )
				await conn.logout();

			// pCloud no longer accepts digest/passworddigest logins: it ignores them and answers
			// "1000 Log in required". Plain password login still works, so only send it encrypted.
			if( !conn.isEncrypted )
				throw new NotSupportedException( "pCloud login requires an encrypted (SSL) server connection." );

			var req = new RequestBuilder( "userinfo" );
			req.add( "getauth", 1L );
			req.add( "logout", true );
			req.add( "username", email );
			req.addSecret( "password", password );
			if( !string.IsNullOrEmpty( deviceId ) )
				req.add( "deviceid", deviceId );
			if( !string.IsNullOrEmpty( emailCode ) )
				req.addSecret( "emailtfacode", emailCode );
			// Set device global parameter
			req.add( "device", deviceInfoString );

			Response response;
			try
			{
				response = await conn.send( req );
			}
			catch( PCloudApiException ex ) when( ex.Result == LoginCodeRequiredResult && string.IsNullOrEmpty( emailCode ) )
			{
				throw new PCloudLoginCodeRequiredException( ex );
			}
			if( response.dict.TryGetValue( "auth", out object auth ) &&
				auth is string token && !string.IsNullOrWhiteSpace( token ) )
			{
				conn.authToken = token;
				return;
			}

			// Binary API login can authenticate this connection without issuing a token.
			// Verify that a credential-free request still identifies the same account.
			if( !response.dict.TryGetValue( "userid", out object userId ) || userId == null )
				throw new AuthenticationException( "pCloud returned neither an authentication token nor an account identity." );

			var verification = await conn.send( new RequestBuilder( "userinfo" ) );
			if( !verification.dict.TryGetValue( "userid", out object verifiedUserId ) ||
				!object.Equals( userId, verifiedUserId ) )
				throw new AuthenticationException( "pCloud did not confirm the authenticated account on this connection." );

			conn.isSessionAuthenticated = true;
		}

		/// <summary>True if the connection's saved auth token still identifies an account; false if pCloud rejected it.</summary>
		public static async Task<bool> verifyAuthToken( this Connection conn )
		{
			if( string.IsNullOrEmpty( conn.authToken ) )
				return false;

			try
			{
				var response = await conn.send( conn.newRequest( "userinfo" ) );
				return response.dict.TryGetValue( "userid", out object userId ) && userId != null;
			}
			// 1000 log in required, 2000 log in failed, 2094/2095 invalid or expired token.
			catch( PCloudApiException ex ) when( ex.Result == 1000 || ex.Result == 2000 || ex.Result == 2094 || ex.Result == 2095 )
			{
				return false;
			}
		}

		/// <summary>Logout</summary>
		public static async Task logout( this Connection conn )
		{
			if( string.IsNullOrEmpty( conn.authToken ) && conn.isSessionAuthenticated )
			{
				// The logout global parameter clears the connection's login even when
				// there is no reusable token for the logout method to invalidate.
				var reset = new RequestBuilder( "getdigest" );
				reset.add( "logout", true );
				await conn.send( reset );
				conn.isSessionAuthenticated = false;
				return;
			}

			var req = conn.newRequest( "logout" );
			var response = await conn.send( req );
			if( !(bool)response[ "auth_deleted" ] )
				throw new ApplicationException( "Unable to logout" );
			conn.authToken = null;
			conn.isSessionAuthenticated = false;
		}

		/// <summary>Change current user's password; requires SSL encrypted server connection.</summary>
		public static Task changePassword( this Connection conn, string oldPassword, string newPassword )
		{
			if( !conn.isEncrypted )
				throw new NotSupportedException( "For security reasons, you must use encrypted connection to change a password." );

			var req = conn.newRequest( "changepassword" );
			req.addSecret( "oldpassword", oldPassword );
			req.addSecret( "newpassword", newPassword );
			return conn.send( req );
		}
	}
}