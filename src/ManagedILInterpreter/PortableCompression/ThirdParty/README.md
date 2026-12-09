These encoder-only files are adapted from ZLibDotNet at commit
4537a337c6b3d725cd761af8b3f3039d3554d91b. The upstream zlib license and
copyright notices are in licenses/ZLibDotNet.txt. The changes isolate the
namespace, omit the inflater and unrelated APIs, and limit this source to the
.NET Standard compatibility build. The encoder algorithm is unchanged.
