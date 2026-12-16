using AlcoBarrier;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class MyJsonTests
    {
        [Fact]
        public void GetMemAddr_ReadsFirstRecordAddress()
        {
            string json = "{\"Records\":[{\"MemAddr\":\"42\"}]}";

            Assert.Equal("42", MyJson.GetMemAddr(json));
        }

        [Fact]
        public void GetMemAddr_ReturnsNullForInvalidPayload()
        {
            Assert.Null(MyJson.GetMemAddr("not json"));
            Assert.Null(MyJson.GetMemAddr("{\"Records\":[]}"));
        }
    }
}
