using System.Diagnostics;
using AgentsSystem;
using Agro;
using AgroServer.Models;

namespace AgroServer.Services;

/// <summary>
/// Reconstructs uploaded scans in the background, one at a time.
/// </summary>
/// <remarks>
/// A job belongs to its scan, not to a connection: the page asks for the scan's state and finds it again after a reload.
/// The result is filed like any uploaded dataset.
/// </remarks>
public sealed class ReconstructionRunner(ScanStore scans, IEnvironmentBuffer layers, IRunStore store) : IDisposable
{
    /// <summary>The kind of a reconstruction in the dataset library.</summary>
    public const string LibraryKind = "scan";

    readonly SemaphoreSlim Turn = new(1, 1);
    readonly Dictionary<string, CancellationTokenSource> Jobs = [];

    /// <summary>Cores a reconstruction may use; the rest is left to simulations.</summary>
    public int Cores { get; set; } = Math.Max(1, Environment.ProcessorCount * 3 / 4);

    /// <exception cref="ScanException">The scan is unknown, empty or being worked on already.</exception>
    /// <exception cref="InvalidDataException">The options make no sense.</exception>
    public ScanRecord Start(string id, ScanStartRequest request)
    {
        var options = new ReconstructionOptions { Extent = request.Extent, Focus = request.Focus, Crs = string.IsNullOrWhiteSpace(request.Crs) ? null : request.Crs };
        options.Validate();
        var scan = scans.Update(id, scan => scan.IsActive ? throw new ScanException("This scan is already being reconstructed.")
            : scan.Files.Length == 0 ? throw new ScanException("This scan has no files.")
            : scan with { State = ScanState.Waiting, Stage = "Waiting", Share = 0, Message = null, Settings = request });
        var stop = new CancellationTokenSource();
        lock (Jobs) Jobs[id] = stop;
        _ = Task.Factory.StartNew(() => Work(scan, options, request.City ?? [], stop), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return scan;
    }

    /// <summary>Asks a job to stop. It does so within a second or two.</summary>
    public bool Cancel(string id)
    {
        lock (Jobs)
        {
            if (!Jobs.TryGetValue(id, out var job)) return false;
            job.Cancel();
            return true;
        }
    }

    void Work(ScanRecord scan, ReconstructionOptions options, string[] city, CancellationTokenSource stop)
    {
        var watch = new Stopwatch();
        var mine = false;
        try
        {
            Turn.Wait(stop.Token);
            mine = true;
            watch.Start();
            scans.Update(scan.Id, s => s with { State = ScanState.Running, Stage = "Starting" });

            var surroundings = new List<EnvironmentDataset>();
            foreach (var hash in city)
            {
                if (!layers.TryGet(new EnvironmentLayerKey(hash), out var entry))
                    throw new InvalidDataException("The server no longer has the city model. Load its file again.");
                if (entry.Dataset.Report?.Reconstruction == null) surroundings.Add(entry.Dataset);
            }

            var (file, report) = Reconstructor.Run(scans.FilesOf(scan), options, surroundings,
                (stage, share) => scans.Update(scan.Id, s => s with { Stage = stage, Share = Math.Round(share, 3) }, save: false), stop.Token, Cores);
            var result = layers.Add(file, EnvironmentFormats.KindOf(ObstacleCategory.Building), scan.Name, new(null)).Dataset.Hash;
            store.Shelve(result, LibraryKind, scan.Name, file.LongLength);
            End(ScanState.Done, null, s => s with { Result = result, Report = report, Share = 1 });
        }
        catch (OperationCanceledException) { End(ScanState.Cancelled, null); }
        catch (InvalidDataException e) { End(ScanState.Failed, e.Message); }
        catch (OutOfMemoryException) { End(ScanState.Failed, "The server ran out of memory. Choose a smaller area."); }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Reconstruction of '{scan.Name}' failed: {e}");
            End(ScanState.Failed, $"The reconstruction failed: {e.Message}");
        }
        finally
        {
            if (mine) Turn.Release();
            lock (Jobs) Jobs.Remove(scan.Id);
            stop.Dispose();
        }

        void End(string state, string? message, Func<ScanRecord, ScanRecord>? also = null)
        {
            var seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
            Console.WriteLine($"Reconstruction of '{scan.Name}': {state} after {seconds:0} s. {message}");
            try { scans.Update(scan.Id, s => (also?.Invoke(s) ?? s) with { State = state, Message = message, Stage = null, Seconds = seconds }); }
            catch (Exception e) when (e is IOException or ScanException) { Console.Error.WriteLine($"ScanStore: the result of '{scan.Name}' could not be recorded: {e.Message}"); }
        }
    }

    /// <summary>Stops all jobs, for a server that shuts down.</summary>
    public void Dispose()
    {
        lock (Jobs)
            foreach (var job in Jobs.Values) job.Cancel();
    }
}
