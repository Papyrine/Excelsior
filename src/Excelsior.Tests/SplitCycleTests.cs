public class SplitCycleTests
{
    public class Node
    {
        public string Name { get; set; } = "";

        [Split]
        public Node? Next { get; set; }
    }

    // A [Split] that leads back into a type already being split would flatten forever. Walking it
    // overflowed the stack, which ends the process with nothing a caller can catch.
    [Test]
    public async Task SplitLeadingBackIntoItselfThrows()
    {
        var bookBuilder = new BookBuilder();
        var exception = await Assert.That(() => bookBuilder.AddSheet(new List<Node>())).Throws<Exception>();

        var inner = exception is TypeInitializationException tie ? tie.InnerException! : exception;
        await Assert.That(inner!.Message).IsEqualTo("Property 'Node.Next': [Split] leads back into 'Node', which is already being split, so its columns never end.");
    }
}
