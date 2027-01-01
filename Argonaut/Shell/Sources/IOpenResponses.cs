using System.Collections.Generic;
using Argonaut.Engine.Http;

namespace Argonaut.Shell.Sources;

/// <summary>The responses open right now, in any tab - which the library must not delete from
/// under the document reading them.</summary>
public interface IOpenResponses
{
    IEnumerable<HttpResponseOrigin> OpenResponses { get; }
}
