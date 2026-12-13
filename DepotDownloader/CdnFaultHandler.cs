// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

#if STEAMPATCH_CDN_FAULT_TEST
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace DepotDownloader
{
    // Acceptance-only handler. Never compiled into the friend distribution.
    internal sealed class CdnFaultHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        static int faults;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token).ConfigureAwait(false);
            var config = ContentDownloader.Config;
            string mode = Environment.GetEnvironmentVariable("STEAMPATCH_CDN_FAULT_TEST");
            if ((mode != "once" && mode != "eight") || !config.LowSpace || config.PlanOnly ||
                config.UseQrCode || config.RememberPassword || string.IsNullOrEmpty(config.InstallDirectory) ||
                !File.Exists(Path.Combine(config.InstallDirectory, ".steampatch-cdn-fault-fixture")) ||
                request.RequestUri == null || !request.RequestUri.AbsolutePath.Contains("/depot/1004/chunk/", StringComparison.Ordinal) ||
                !response.IsSuccessStatusCode)
                return response;
            int n = Interlocked.Increment(ref faults);
            if (n > (mode == "once" ? 1 : 8)) return response;
            using (response)
            {
                var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                byte[] prefix = new byte[64];
                await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
            }
            Console.WriteLine($"CDN_ACCEPTANCE_BODY_ABORT attempt={n} bytes=64");
            throw new HttpRequestException("Acceptance-only interruption after reading real CDN body prefix.");
        }
    }
}
#endif
