using Newtonsoft.Json;

namespace FormaBackup.ApiClient.RestApiResponses;

public class FolderResponse
{
    [JsonProperty("data")] public FolderContentsResponseData Data { get; set; }
}