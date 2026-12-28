using System.Runtime.CompilerServices;

// The bots in the workshop project speak the same messages as a real player, one layer down.
[assembly: InternalsVisibleTo("Terraform.Workshop")]

// Nothing in a scene refers to this assembly, and it must be in a build all the same.
[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]
