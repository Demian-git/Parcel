#:project src/Parcel.Core/Parcel.Core.csproj
// Writes the list of a file's pieces beside it, for build.sh.
using Parcel.Core;

using var file = File.OpenRead(args[0]);
File.WriteAllBytes(args[0] + Updater.ListEnding, Pieces.Write(Pieces.Cut(file)));
