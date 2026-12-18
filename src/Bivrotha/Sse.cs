using System.Collections.Generic;
using System.Text;

namespace Bivrotha
{
    /// <summary>Incremental server-sent-events parser: feed text chunks, get events.</summary>
    public sealed class Sse
    {
        readonly StringBuilder buf = new StringBuilder();
        string evName = "message";
        string id = "";
        readonly List<string> data = new List<string>();

        /// <summary>Complete events as (event, id, data); id is "" when absent.</summary>
        public List<(string Event, string Id, string Data)> Feed(string chunk)
        {
            buf.Append(chunk);
            var output = new List<(string, string, string)>();
            int i;
            while ((i = buf.ToString().IndexOf('\n')) >= 0)
            {
                var line = buf.ToString(0, i).TrimEnd('\r');
                buf.Remove(0, i + 1);
                if (line.Length == 0)
                {
                    if (data.Count > 0) output.Add((evName, id, string.Join("\n", data)));
                    evName = "message";
                    id = "";
                    data.Clear();
                }
                else if (line[0] != ':')
                {
                    var c = line.IndexOf(':');
                    var k = c < 0 ? line : line.Substring(0, c);
                    var v = c < 0 ? "" : line.Substring(c + 1);
                    if (v.StartsWith(" ")) v = v.Substring(1);
                    if (k == "event") evName = v;
                    else if (k == "id") id = v;
                    else if (k == "data") data.Add(v);
                }
            }
            return output;
        }
    }
}
