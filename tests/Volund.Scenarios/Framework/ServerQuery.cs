using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Bench.Harness;

namespace Volund.Scenarios.Framework
{
    public delegate string ServerHandler(long sender, string[] args, ServerAnswer answer);

    public sealed class ServerQuery
    {
        private readonly ServerHandler handler;

        internal ServerQuery(string name, ServerHandler handler)
        {
            Name = name;
            this.handler = handler;
        }

        public string Name { get; }

        public IEnumerator Ask(TestContext ctx, string[] args, Action<ServerReply> got, float timeoutSeconds = 10f)
        {
            ServerReply reply = null;
            yield return Send(args, r => reply = r, timeoutSeconds);
            if (reply.Error != null)
            {
                ctx.Fail($"server query {Name}: {reply.Error}");
                got(null);
                yield break;
            }
            got(reply.For(ctx));
        }

        public IEnumerator Send(string[] args, Action<ServerReply> got, float timeoutSeconds = 10f)
        {
            args = args ?? Array.Empty<string>();
            if (HarnessMode.ClientOfServer)
            {
                if (!ServerLink.Connected)
                {
                    got(ServerReply.Failed(Name, "not connected to the server"));
                    yield break;
                }
                ServerLink.Reply raw = null;
                yield return ServerLink.Query(Name, args, r => raw = r, timeoutSeconds);
                if (raw == null) got(ServerReply.Failed(Name, $"no reply within {timeoutSeconds:0.##} s"));
                else if (!raw.Ok) got(ServerReply.Failed(Name, raw.Error ?? "error with no message"));
                else got(new ServerReply(Name, raw.Values, null));
                yield break;
            }
            if (!Observe.IsServer)
            {
                got(ServerReply.Failed(Name, "this process is neither the server nor a client of the dedicated test server"));
                yield break;
            }
            got(Local(args));
        }

        private ServerReply Local(string[] args)
        {
            var values = new List<KeyValuePair<string, string>>();
            string error;
            try { error = Answer(ZNet.GetUID(), args, values); }
            catch (Exception e) { error = $"the handler threw {e.GetType().Name}: {e.Message}"; }
            if (error != null) return ServerReply.Failed(Name, error);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in values) map[kv.Key] = kv.Value;
            return new ServerReply(Name, map, null);
        }

        internal string Answer(long sender, string[] args, List<KeyValuePair<string, string>> values)
        {
            var answer = new ServerAnswer(values);
            return handler(sender, args ?? Array.Empty<string>(), answer);
        }
    }

    public sealed class ServerAnswer
    {
        private readonly List<KeyValuePair<string, string>> values;
        private readonly HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);

        internal ServerAnswer(List<KeyValuePair<string, string>> values) => this.values = values;

        public ServerAnswer Put(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || !keys.Add(key)) throw new ArgumentException($"reply key '{key}' is empty or given twice");
            values.Add(new KeyValuePair<string, string>(key, value ?? ""));
            return this;
        }

        public ServerAnswer Put(string key, bool value) => Put(key, value ? "true" : "false");
        public ServerAnswer Put(string key, long value) => Put(key, Observe.Text(value));
        public ServerAnswer Put(string key, double value) => Put(key, Observe.Text(value));
        public ServerAnswer Put(string key, double? value) => Put(key, value.HasValue ? Observe.Text(value.Value) : "null");
        public ServerAnswer Put(string key, long? value) => Put(key, value.HasValue ? Observe.Text(value.Value) : "null");
    }

    public sealed class ServerReply
    {
        private readonly IReadOnlyDictionary<string, string> values;
        private readonly TestContext ctx;

        internal ServerReply(string query, IReadOnlyDictionary<string, string> values, string error, TestContext ctx = null)
        {
            Query = query;
            this.values = values ?? new Dictionary<string, string>();
            Error = error;
            this.ctx = ctx;
        }

        internal static ServerReply Failed(string query, string error) => new ServerReply(query, null, error);

        internal ServerReply For(TestContext context) => new ServerReply(Query, values, Error, context);

        public string Query { get; }

        public string Error { get; }

        public IReadOnlyDictionary<string, string> Values => values;

        public bool Has(string key) => values.ContainsKey(key);

        public string Text(string key)
        {
            if (values.TryGetValue(key, out string value)) return value;
            ctx?.Fail($"server query {Query}: no '{key}' in the reply");
            return null;
        }

        public bool? Bool(string key) => Parse(key, s => s == "true" ? true : s == "false" ? false : (bool?)null);

        public long? Long(string key) =>
            Parse(key, s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : (long?)null);

        public double? Double(string key) =>
            Parse(key, s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : (double?)null, allowNull: true);

        private T? Parse<T>(string key, Func<string, T?> parse, bool allowNull = false) where T : struct
        {
            string text = Text(key);
            if (text == null) return null;
            if (allowNull && text == "null") return null;
            T? value = parse(text);
            if (value == null) ctx?.Fail($"server query {Query}: '{key}' is '{text}', not a {typeof(T).Name}");
            return value;
        }

        public override string ToString() => Error ?? string.Join(" ", System.Linq.Enumerable.Select(values, kv => kv.Key + "=" + kv.Value));
    }
}
