using System.Globalization;
using Newtonsoft.Json.Linq;
using RevitMCPSDK.API.Interfaces;

namespace RevitMCPCommandSet.Commands.Documents
{
    public sealed class GetDocumentStateCommand(Func<long?, JObject> read) : IRevitCommand
    {
        public string CommandName => "get_document_state";
        public object Execute(JObject parameters, string requestId) => read(null);
    }

    public sealed class GetDocumentChangesCommand(Func<long?, JObject> read) : IRevitCommand
    {
        public string CommandName => "get_document_changes";

        public object Execute(JObject parameters, string requestId)
        {
            var token = parameters?["since_seq"];
            if (token?.Type != JTokenType.Integer ||
                !long.TryParse(token.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long since))
                throw new ArgumentException("since_seq must be a signed 64-bit integer.");
            return read(since);
        }
    }
}
