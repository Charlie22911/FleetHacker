using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace MediaReviewer
{
    public sealed class ScanOptions
    {
        public const int MaxModifiedAgeYears = 200;
        public string RootPath;
        public int WorkerCount = 4, ModifiedAgeYears;
        public string ManifestRootIdentity, ManifestSourceHead;
        public bool ExcludeApplicationData = true, IncludeRootFiles = true, ScanArchives, SniffRenamed = true;
        public string[] Extensions = Formats.Quick;
        public long CutoffUtcTicks;
        public FingerprintPolicy FingerprintPolicy = MediaReviewer.FingerprintPolicy.Full();
        public static ScanOptions FromJson(string json)
        {
            var serializer = new JavaScriptSerializer();
            var options = serializer.Deserialize<ScanOptions>(json);
            // Retain the old JSON shape for imported/resumed manifests, but never resume
            // production sampling. Completed legacy records remain unchanged.
            options.FingerprintPolicy = MediaReviewer.FingerprintPolicy.Full();
            return options;
        }

        internal ScanOptions Copy()
        {
            var copy = (ScanOptions)MemberwiseClone();
            copy.Extensions = (string[])Extensions.Clone();
            copy.FingerprintPolicy = MediaReviewer.FingerprintPolicy.Full();
            return copy;
        }

        internal void Validate()
        {
            if (WorkerCount < 1 || WorkerCount > 8 || ModifiedAgeYears < 0 || ModifiedAgeYears > MaxModifiedAgeYears || Extensions == null || Extensions.Length == 0)
                throw new ArgumentException("Choose 1–8 workers, an age of 0–200 years, and selected media types.");
            Extensions = Extensions.Select(x => x.TrimStart('.').ToLowerInvariant()).Distinct().ToArray();
            if (Extensions.Any(x => !Formats.Supported(x)))
                throw new ArgumentException("An unknown media extension was selected. Use the available image, RAW and video families.");
            FingerprintPolicy = MediaReviewer.FingerprintPolicy.Full();
            RootPath = Paths.Source(RootPath);
            if (ModifiedAgeYears == 0)
                CutoffUtcTicks = 0;
            else if (CutoffUtcTicks == 0)
                CutoffUtcTicks = DateTime.UtcNow.AddYears(-ModifiedAgeYears).Ticks;
        }
    }
}
