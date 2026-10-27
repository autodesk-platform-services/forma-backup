using System.Text.Json;
using System.Text.Json.Serialization;

namespace FormaBackup.ApiClient.RestApiResponses;

public class FolderResponse
{
    [JsonPropertyName("data")] public FolderContentsResponseData Data { get; set; }
}