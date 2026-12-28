using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void CheckDeveloperExtras()
    {
        var heap = InspectorHeap.Read("""
            {"snapshot":{"meta":{"node_fields":["name","self_size","type","detachedness"],
              "node_types":["string","number",["object","string","native"],"number"]}},
             "strings":["Object","private text","HTMLDivElement"],
             "nodes":[0,20,0,0, 0,22,0,0, 1,31,1,0, 2,35,2,2]}
            """u8.ToArray());
        Check(heap.Nodes == 4 && heap.Bytes == 108 && heap.Filter("object", 0).Single().Count == 2 &&
            heap.Filter("strings", 1).Single().Bytes == 31 && heap.Filter("", 2).Single().Name == "HTMLDivElement" &&
            !heap.Filter("private text", 0).Any(), "V8 schema, aggregate bytes, detached nodes and string privacy.");
        var rejected = false;
        try
        {
            InspectorHeap.Read("""
                {"snapshot":{"meta":{"node_fields":["name","self_size","type"],"node_types":["string","number",["string"]]}},
                 "strings":[[]],"nodes":[0,1,0]}
                """u8.ToArray());
        }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "Reject invalid V8 string tables before scanning the node references.");
        var image = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 1, 2, 3, 255, 249, 250, 255, 255 }, 8);
        var bins = InspectorSpeedIndex.Histogram(image);
        Check(bins.Sum() == 3 && bins[3] == 1 && bins[258] == 1 && bins[513] == 1 &&
            InspectorSpeedIndex.Measure([(0, [0]), (100, [1]), (200, [2])], 50) == 150 &&
            InspectorSpeedIndex.Measure([(0, [0]), (100, [1])], 101) == null,
            "Speed Index excludes near-white, integrates visual progress and requires a post-paint frame.");
        Check(InspectorView.NetworkMediaType("application/octet-stream", "https://example.test/a.woff2?x") == "Font" &&
            InspectorView.NetworkMediaType(" VIDEO/WebM;codecs=a", "") == "Video" &&
            InspectorView.NetworkMediaType("text/html", "https://example.test/a.wav") == "Resource",
            "Media preview respects explicit response types and falls back on URL extensions for generic binary data.");
        var wave = Convert.FromHexString("524946462800000057415645666d74201000000001000100401f0000803e00000200100064617461040000000080ff7f");
        Check(InspectorView.WavePreview(wave) is { IsFrozen: true } && InspectorView.WavePreview(wave[..44]) == null,
            "Media preview draws PCM samples and rejects a truncated waveform.");
    }
}
