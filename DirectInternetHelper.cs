using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Xml;

public sealed class UpnpPortMappingResult
{
    public bool Success;
    public string Message;
    public string RouterWanAddress;
    public string ControlUrl;
    public string ServiceType;
    public int ExternalPort;
}

public static class DirectInternetHelper
{
    private const string SsdpMulticastAddress = "239.255.255.250";
    private const int SsdpPort = 1900;

    private const uint StunMagicCookie = 0x2112A442;
    private const int StunPort = 19302;

    // STUN reveals the public-facing address observed by an external server.
    // It does not itself open a port or guarantee that inbound traffic can reach us.
    public static Task<string> DiscoverPublicIPv4Async()
    {
        return Task.Run(DiscoverPublicIPv4);
    }

    private static string DiscoverPublicIPv4()
    {
        string[] stunHosts =
        {
            "stun.l.google.com",
            "stun.cloudflare.com"
        };

        int[] stunPorts = { 19302, 3478 };

        for (int i = 0; i < stunHosts.Length; i++)
        {
            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(stunHosts[i]);

                foreach (IPAddress address in addresses)
                {
                    if (address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    string result = QueryStun(address, stunPorts[i]);

                    if (!string.IsNullOrEmpty(result))
                        return result;
                }
            }
            catch
            {
                // Try the next public STUN endpoint.
            }
        }

        return null;
    }

    private static string QueryStun(IPAddress serverAddress, int serverPort)
    {
        using (UdpClient udp = new UdpClient(AddressFamily.InterNetwork))
        {
            udp.Client.ReceiveTimeout = 3000;
            udp.Connect(new IPEndPoint(serverAddress, serverPort));

            byte[] request = new byte[20];

            // Binding Request: type 0x0001, no attributes.
            request[0] = 0x00;
            request[1] = 0x01;
            request[2] = 0x00;
            request[3] = 0x00;

            request[4] = 0x21;
            request[5] = 0x12;
            request[6] = 0xA4;
            request[7] = 0x42;

            byte[] transactionId = new byte[12];

            using (System.Security.Cryptography.RandomNumberGenerator rng =
                   System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(transactionId);
            }

            Buffer.BlockCopy(transactionId, 0, request, 8, 12);

            udp.Send(request, request.Length);

            IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            byte[] response = udp.Receive(ref remote);

            if (response == null || response.Length < 20)
                return null;

            // Binding Success Response.
            if (response[0] != 0x01 || response[1] != 0x01)
                return null;

            if (response[4] != 0x21 ||
                response[5] != 0x12 ||
                response[6] != 0xA4 ||
                response[7] != 0x42)
            {
                return null;
            }

            for (int i = 0; i < 12; i++)
            {
                if (response[8 + i] != transactionId[i])
                    return null;
            }

            int messageLength = ReadUInt16(response, 2);
            int offset = 20;
            int end = Math.Min(response.Length, 20 + messageLength);

            while (offset + 4 <= end)
            {
                ushort attributeType = ReadUInt16(response, offset);
                int attributeLength = ReadUInt16(response, offset + 2);
                int valueOffset = offset + 4;

                if (valueOffset + attributeLength > end)
                    break;

                // Prefer XOR-MAPPED-ADDRESS (0x0020).
                if (attributeType == 0x0020 &&
                    attributeLength >= 8 &&
                    response[valueOffset + 1] == 0x01)
                {
                    byte[] ipBytes = new byte[4];

                    ipBytes[0] = (byte)(response[valueOffset + 4] ^ 0x21);
                    ipBytes[1] = (byte)(response[valueOffset + 5] ^ 0x12);
                    ipBytes[2] = (byte)(response[valueOffset + 6] ^ 0xA4);
                    ipBytes[3] = (byte)(response[valueOffset + 7] ^ 0x42);

                    return new IPAddress(ipBytes).ToString();
                }

                // Legacy MAPPED-ADDRESS (0x0001).
                if (attributeType == 0x0001 &&
                    attributeLength >= 8 &&
                    response[valueOffset + 1] == 0x01)
                {
                    byte[] ipBytes = new byte[4];
                    Buffer.BlockCopy(response, valueOffset + 4, ipBytes, 0, 4);
                    return new IPAddress(ipBytes).ToString();
                }

                offset = valueOffset + ((attributeLength + 3) & ~3);
            }
        }

        return null;
    }

    private static ushort ReadUInt16(byte[] data, int offset)
    {
        return (ushort)((data[offset] << 8) | data[offset + 1]);
    }

    // Attempts to create a UDP port-forwarding rule on a UPnP-enabled router.
    public static Task<UpnpPortMappingResult> TryCreatePortMappingAsync(
        string localIPv4,
        int internalPort,
        int externalPort)
    {
        return Task.Run(() =>
            TryCreatePortMapping(localIPv4, internalPort, externalPort));
    }

    private static UpnpPortMappingResult TryCreatePortMapping(
        string localIPv4,
        int internalPort,
        int externalPort)
    {
        UpnpPortMappingResult result = new UpnpPortMappingResult
        {
            Success = false,
            ExternalPort = externalPort,
            Message = "UPnP router discovery failed."
        };

        try
        {
            if (string.IsNullOrWhiteSpace(localIPv4) ||
                internalPort < 1 || internalPort > 65535 ||
                externalPort < 1 || externalPort > 65535)
            {
                result.Message = "Invalid local IP or port.";
                return result;
            }

            string location = DiscoverInternetGatewayLocation();

            if (string.IsNullOrEmpty(location))
            {
                result.Message =
                    "No UPnP Internet Gateway found. Manual UDP port forwarding is required.";
                return result;
            }

            Uri descriptionUri = new Uri(location);
            XmlDocument description = DownloadXml(descriptionUri);

            UpnpService service = FindWanService(description, descriptionUri);

            if (service == null)
            {
                result.Message =
                    "Router found, but no WANIPConnection/WANPPPConnection service was available.";
                return result;
            }

            result.ControlUrl = service.ControlUri.ToString();
            result.ServiceType = service.ServiceType;

            try
            {
                string wanResponse = SendSoapAction(
                    service,
                    "GetExternalIPAddress",
                    string.Empty
                );

                result.RouterWanAddress =
                    FindXmlElementValue(wanResponse, "NewExternalIPAddress");
            }
            catch
            {
                // Some routers do not implement this optional query correctly.
            }

            string arguments =
                "<NewRemoteHost></NewRemoteHost>" +
                "<NewExternalPort>" + externalPort + "</NewExternalPort>" +
                "<NewProtocol>UDP</NewProtocol>" +
                "<NewInternalPort>" + internalPort + "</NewInternalPort>" +
                "<NewInternalClient>" + localIPv4 + "</NewInternalClient>" +
                "<NewEnabled>1</NewEnabled>" +
                "<NewPortMappingDescription>Unity NGO Direct Game</NewPortMappingDescription>" +
                "<NewLeaseDuration>0</NewLeaseDuration>";

            SendSoapAction(service, "AddPortMapping", arguments);

            result.Success = true;
            result.Message =
                "UPnP mapped public UDP " + externalPort +
                " to " + localIPv4 + ":" + internalPort + ".";

            return result;
        }
        catch (WebException ex)
        {
            string detail = ex.Message;

            if (ex.Response != null)
            {
                try
                {
                    using (Stream stream = ex.Response.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream))
                        detail += " " + reader.ReadToEnd();
                }
                catch
                {
                    // Preserve the original WebException message.
                }
            }

            result.Message =
                "Router refused the UPnP mapping. Manual forwarding may be needed. " + detail;

            return result;
        }
        catch (Exception ex)
        {
            result.Message =
                "UPnP mapping failed. Manual UDP port forwarding may be needed. " +
                ex.Message;

            return result;
        }
    }

    public static Task TryDeletePortMappingAsync(
        string controlUrl,
        string serviceType,
        int externalPort)
    {
        return Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(controlUrl) ||
                    string.IsNullOrEmpty(serviceType) ||
                    externalPort < 1 || externalPort > 65535)
                {
                    return;
                }

                UpnpService service = new UpnpService
                {
                    ControlUri = new Uri(controlUrl),
                    ServiceType = serviceType
                };

                string arguments =
                    "<NewRemoteHost></NewRemoteHost>" +
                    "<NewExternalPort>" + externalPort + "</NewExternalPort>" +
                    "<NewProtocol>UDP</NewProtocol>";

                SendSoapAction(service, "DeletePortMapping", arguments);
            }
            catch
            {
                // A stale mapping can be removed from the router's UPnP page.
            }
        });
    }

    private static string DiscoverInternetGatewayLocation()
    {
        string[] searchTargets =
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
            "upnp:rootdevice"
        };

        using (UdpClient udp = new UdpClient(AddressFamily.InterNetwork))
        {
            udp.Client.ReceiveTimeout = 900;

            IPEndPoint multicast = new IPEndPoint(
                IPAddress.Parse(SsdpMulticastAddress),
                SsdpPort
            );

            foreach (string target in searchTargets)
            {
                string request =
                    "M-SEARCH * HTTP/1.1\r\n" +
                    "HOST: " + SsdpMulticastAddress + ":" + SsdpPort + "\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 1\r\n" +
                    "ST: " + target + "\r\n\r\n";

                byte[] bytes = Encoding.ASCII.GetBytes(request);
                udp.Send(bytes, bytes.Length, multicast);
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(3);

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] response = udp.Receive(ref remote);
                    string text = Encoding.ASCII.GetString(response);

                    string[] lines = text.Split(
                        new[] { "\r\n" },
                        StringSplitOptions.RemoveEmptyEntries
                    );

                    foreach (string line in lines)
                    {
                        if (line.StartsWith(
                            "LOCATION:",
                            StringComparison.OrdinalIgnoreCase))
                        {
                            return line.Substring("LOCATION:".Length).Trim();
                        }
                    }
                }
                catch (SocketException)
                {
                    // Continue waiting until the overall discovery deadline.
                }
            }
        }

        return null;
    }

    private static XmlDocument DownloadXml(Uri uri)
    {
        HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
        request.Method = "GET";
        request.Timeout = 4000;
        request.ReadWriteTimeout = 4000;

        using (WebResponse response = request.GetResponse())
        using (Stream stream = response.GetResponseStream())
        {
            XmlDocument document = new XmlDocument();
            document.XmlResolver = null;
            document.Load(stream);
            return document;
        }
    }

    private static UpnpService FindWanService(
        XmlDocument document,
        Uri descriptionUri)
    {
        XmlNodeList services = document.GetElementsByTagName("service");

        foreach (XmlNode serviceNode in services)
        {
            string serviceType = ChildText(serviceNode, "serviceType");
            string controlUrl = ChildText(serviceNode, "controlURL");

            if (string.IsNullOrEmpty(serviceType) ||
                string.IsNullOrEmpty(controlUrl))
            {
                continue;
            }

            bool isWanService =
                serviceType.IndexOf("WANIPConnection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                serviceType.IndexOf("WANPPPConnection", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!isWanService)
                continue;

            Uri controlUri;

            if (!Uri.TryCreate(controlUrl, UriKind.Absolute, out controlUri))
                controlUri = new Uri(descriptionUri, controlUrl);

            return new UpnpService
            {
                ControlUri = controlUri,
                ServiceType = serviceType
            };
        }

        return null;
    }

    private static string ChildText(XmlNode parent, string localName)
    {
        foreach (XmlNode child in parent.ChildNodes)
        {
            if (string.Equals(child.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                return child.InnerText.Trim();
        }

        return null;
    }

    private static string FindXmlElementValue(string xml, string localName)
    {
        XmlDocument document = new XmlDocument();
        document.XmlResolver = null;
        document.LoadXml(xml);

        XmlNodeList nodes = document.GetElementsByTagName(localName);

        if (nodes.Count == 0)
            return null;

        return nodes[0].InnerText.Trim();
    }

    private static string SendSoapAction(
        UpnpService service,
        string action,
        string arguments)
    {
        string envelope =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            "<u:" + action + " xmlns:u=\"" + service.ServiceType + "\">" +
            arguments +
            "</u:" + action + ">" +
            "</s:Body>" +
            "</s:Envelope>";

        byte[] bytes = Encoding.UTF8.GetBytes(envelope);

        HttpWebRequest request =
            (HttpWebRequest)WebRequest.Create(service.ControlUri);

        request.Method = "POST";
        request.ContentType = "text/xml; charset=\"utf-8\"";
        request.Headers.Add(
            "SOAPAction",
            "\"" + service.ServiceType + "#" + action + "\""
        );
        request.Timeout = 5000;
        request.ReadWriteTimeout = 5000;
        request.ContentLength = bytes.Length;

        using (Stream stream = request.GetRequestStream())
            stream.Write(bytes, 0, bytes.Length);

        using (WebResponse response = request.GetResponse())
        using (Stream responseStream = response.GetResponseStream())
        using (StreamReader reader = new StreamReader(responseStream))
            return reader.ReadToEnd();
    }

    private sealed class UpnpService
    {
        public Uri ControlUri;
        public string ServiceType;
    }
}
