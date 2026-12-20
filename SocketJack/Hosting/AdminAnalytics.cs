#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace SocketJack.Hosting
{
    public sealed partial class AdminPanel
    {
        private readonly Queue<Sample> samples = new Queue<Sample>();
        private sealed class Sample
        {
            public DateTimeOffset Time { get; } = DateTimeOffset.UtcNow;
            public string Site { get; set; } = "";
            public string Route { get; set; } = "";
            public string Method { get; set; } = "";
            public int Status { get; set; }
            public int Duration { get; set; }
            public bool Registered { get; set; }
            public Guid Visitor { get; set; }
        }

        /// <summary>
        /// Record after a response completes. Provide the route template, never a raw URL or a credential.
        /// Optional, pseudonymous visitor IDs allow visit counting. Only the last 5,000 requests
        /// are held in memory. The visitor identifiers are excluded from API responses.
        /// </summary>
        public void RecordRequest(string site, string method, string routeTemplate, int status,
            TimeSpan duration, bool registered = false, Guid visitor = default)
        {
            if (string.IsNullOrWhiteSpace(routeTemplate) || routeTemplate[0] != '/') return;
            var route = routeTemplate.Split('?', '#')[0];
            if (route.Length > 256 || route.Any(char.IsControl) || string.IsNullOrWhiteSpace(site) ||
                site.Length > 128 || site.Any(char.IsControl) || string.IsNullOrWhiteSpace(method) ||
                method.Length > 12 || method.Any(c => !char.IsLetter(c)) || status < 100 || status > 599)
                return;
            lock (samples)
            {
                if (samples.Count >= 5000) samples.Dequeue();
                samples.Enqueue(new Sample { Site = site, Method = method.ToUpperInvariant(), Route = route, Status = status,
                    Duration = (int)Math.Min(int.MaxValue, Math.Max(0, duration.TotalMilliseconds)), Registered = registered, Visitor = visitor });
            }
        }

        private object Analytics(string action)
        {
            Sample[] list;
            lock (samples) list = samples.ToArray();
            if (action == "logs")
                return new { rows = Enumerable.Reverse(list).Select(s => new
                    { time = s.Time, site = s.Site, method = s.Method, route = s.Route, status = s.Status, ms = s.Duration, registered = s.Registered }) };

            var groups = list.GroupBy(s => new { s.Site, s.Registered }).Select(g =>
            {
                var times = g.Select(s => s.Duration).OrderBy(v => v).ToArray();
                var visitors = g.Where(s => s.Visitor != Guid.Empty).GroupBy(s => s.Visitor).ToArray();
                var visits = 0;
                foreach (var visitor in visitors)
                {
                    DateTimeOffset? last = null;
                    foreach (var hit in visitor)
                    {
                        if (last == null || hit.Time - last.Value >= TimeSpan.FromMinutes(30)) visits++;
                        last = hit.Time;
                    }
                }
                return new
                {
                    site = g.Key.Site, audience = g.Key.Registered ? "Registered" : "Guests", requests = times.Length,
                    views = g.Count(s => s.Method == "GET" && s.Status >= 200 && s.Status < 400), visits, visitors = visitors.Length,
                    errors = g.Count(s => s.Status >= 400), meanMs = Math.Round(times.Average(), 1),
                    p95Ms = times[(int)Math.Ceiling(0.95 * times.Length) - 1]
                };
            }).ToArray();
            return new
            {
                metrics = new Dictionary<string, int> { ["Requests"] = list.Length, ["Visits"] = groups.Sum(g => g.visits),
                    ["Visitors"] = list.Select(s => s.Visitor).Where(v => v != Guid.Empty).Distinct().Count(),
                    ["Server errors"] = list.Count(s => s.Status >= 500) },
                rows = groups, message = "Latest 5,000 requests. Visit counts require a pseudonymous visitor ID."
            };
        }
    }
}
