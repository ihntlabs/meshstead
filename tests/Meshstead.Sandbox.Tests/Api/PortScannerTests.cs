namespace Meshstead.Sandbox.Tests.Api;

public class PortScannerTests
{
    [Fact]
    public void parses_tcp_and_tcp6_listening_ports_sorted_and_without_forwarder()
    {
        const string sample = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 0100007F:0C38 00000000:0000 0A 00000000:00000000 00:00000000 00000000 10002        0 100 1 00000000 100 0 0 10 0
               1: 0100007F:1435 00000000:0000 0A 00000000:00000000 00:00000000 00000000 10001        0 101 1 00000000 100 0 0 10 0
               2: 0100007F:1F90 0100007F:C350 01 00000000:00000000 00:00000000 00000000 10001        0 102 1 00000000 100 0 0 10 0
              sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 00000000000000000000000000000000:0BB8 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000 10001 0 103 1 00000000 100 0 0 10 0
               1: 00000000000000000000000001000000:1435 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000 10001 0 104 1 00000000 100 0 0 10 0
               2: 00000000:0000 00000000:0000 0A 00000000:00000000 00:00000000 00000000 10001        0 105 1 00000000 100 0 0 10 0
            """;

        // 0C38 = 3128 (forwarder, excluded), 0000 = 0 (excluded), 01 state = established 8080 (excluded)
        // 0BB8 = 3000, 1435 = 5173 (appears twice, deduplicated)
        PortScanner.ParseProcNetTcp(sample).ShouldBe([3000, 5173]);
    }
}
