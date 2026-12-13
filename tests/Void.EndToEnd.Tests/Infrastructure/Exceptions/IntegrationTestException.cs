using System;

namespace Void.EndToEnd.Tests.Infrastructure.Exceptions;

public class IntegrationTestException(string? message = null, Exception? innerException = null) : Exception(message, innerException);
