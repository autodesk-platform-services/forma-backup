using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.RestApiResponses;

/*
 * https://aps.autodesk.com/en/docs/oauth/v2/reference/http/gettoken-POST/
 */
public class AuthenticateResponse
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; }

    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
}