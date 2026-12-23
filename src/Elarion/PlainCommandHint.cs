using Elarion.Abstractions;
using Elarion.Abstractions.Results;

namespace Elarion;

/// <summary>
/// The half of a "nothing is registered" message that applies when a send asked for a handler that answers nothing. A
/// plain <see cref="ICommand"/> does not say what its handler answers, so the send compiles for one that answers a value
/// too, and only the exception can name the way out where <c>ELREQ004</c> did not see the handler.
/// </summary>
internal static class PlainCommandHint {
    public static string For(Type requestType, Type responseType) {
        return responseType == typeof(Unit) && typeof(ICommand).IsAssignableFrom(requestType)
            ? $" The send asked for a handler that answers nothing. If the handler of {requestType.FullName} answers a "
              + "value, declare it on the command with ICommand<TSelf, TResponse>, or name both type arguments of the send."
            : "";
    }
}
