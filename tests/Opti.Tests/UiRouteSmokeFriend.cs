using System.Runtime.CompilerServices;

// The separately built, hosted-CI-only WPF route fixture reuses the established
// local fake services and synthetic profile. Nothing in Opti ships this test assembly.
[assembly: InternalsVisibleTo("Opti.UiRouteSmoke")]
