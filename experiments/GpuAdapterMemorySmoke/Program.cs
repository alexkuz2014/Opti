using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Opti.Native;
using Opti.Workflow.Monitoring;

// Standalone read-only engineering proof. The actual trusted workflow must verify the exact clean source and
// disposable hosted runner. These environment/argument checks prevent accidental invocation, not authenticate CI.
if (args is not ["--observe-adapter-memory-only"] || !OperatingSystem.IsWindowsVersionAtLeast(10,0,19041) ||
    RuntimeInformation.ProcessArchitecture != Architecture.X64 || !EqualsEnv("GITHUB_ACTIONS","true") ||
    !EqualsEnv("RUNNER_OS","Windows") || !EqualsEnv("RUNNER_ENVIRONMENT","github-hosted") ||
    !EqualsEnv("OPTI_DXCORE_MEMORY_PROOF_AUTHORIZED","1")) return 77;
var head = Environment.GetEnvironmentVariable("OPTI_DXCORE_MEMORY_PROOF_SOURCE_HEAD");
if (head is not { Length:40 } || head.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
    !EqualsEnv("OPTI_DXCORE_MEMORY_PROOF_APPROVED_HEAD",head)) return 77;
using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(6));
GpuAdapterMemoryObservation snapshot;
try { snapshot = await new WindowsGpuResourceObservationService().ReadAsync(cancellation.Token); }
catch (OperationCanceledException) { snapshot = GpuAdapterMemoryObservation.Unknown(GpuResourceReason.BudgetElapsed); }
var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
var receipt = JsonSerializer.Serialize(new { schema = "opti.dxcore.adapter-memory-proof.v1", snapshot }, options);
if (receipt.Length > 8192) return 2;
Console.WriteLine(receipt); // fixed numeric rows and enum labels only; no raw identifiers, paths or exceptions
// A real adapter-wide memory observation needs at least one confirmed segment. Unknown/no hardware is not a pass.
return snapshot.Availability is GpuResourceAvailability.Available or GpuResourceAvailability.Partial &&
    snapshot.Coverage is { } coverage && coverage.ValidDedicated + coverage.ValidShared > 0 ? 0 :
    snapshot.Availability == GpuResourceAvailability.Failed ? 2 : 3;
static bool EqualsEnv(string name,string expected) => string.Equals(Environment.GetEnvironmentVariable(name),expected,StringComparison.Ordinal);
