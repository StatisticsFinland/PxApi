using PxApi.Exceptions;
using PxApi.Models;

namespace PxApi.UnitTests.ExceptionTests
{
    [TestFixture]
    public class BinaryBlobSynchronizationExceptionTests
    {
        [Test]
        public void Constructor_WithThreeParameters_PreservesPublicSignature()
        {
            Type[] parameterTypes = [typeof(PxFileRef), typeof(DateTime), typeof(string)];

            Assert.That(
                typeof(BinaryBlobSynchronizationException).GetConstructor(parameterTypes),
                Is.Not.Null);
        }
    }
}
