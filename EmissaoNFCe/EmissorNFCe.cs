using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace JpManifestoNFE.EmissaoNFCe;

public sealed record ResultadoNFCe(
    string ChaveAcesso, int CodigoLote, string MotivoLote,
    int? CodigoNota, string? MotivoNota, string? NumeroProtocolo,
    string XmlResposta, string? XmlAutorizado)
{
    public bool Autorizada => XmlAutorizado is not null;
}

/// <summary>Prepara e transmite NFC-e 4.00 online, com resposta síncrona e QR Code versão 3.</summary>
public sealed class EmissorNFCe : SefazWebService, IDisposable
{
    private const string Versao = "4.00";
    private const string Soap = "http://www.w3.org/2003/05/soap-envelope";
    private const string Wsdl = DEFAULT_NAMESPACE + "/wsdl/NFeAutorizacao4";
    private readonly HttpClient http;
    private readonly Uri autorizacao;
    private readonly Uri consultaQrCode;
    private readonly string consultaChave;
    private readonly string codigoUf;
    private readonly string codigoAmbiente;

    public EmissorNFCe(X509Certificate2 certificado, SchemaHelper schemas, UfIBGE uf,
        TipoAmbiente ambiente, Uri autorizacao, Uri consultaQrCode, Uri consultaChave)
        : this(certificado, schemas, uf, ambiente, autorizacao, consultaQrCode,
            consultaChave?.OriginalString ?? throw new ArgumentNullException(nameof(consultaChave)))
    {
    }

    /// <param name="consultaChave">Valor exato de urlChave publicado para a UF, inclusive quando vier sem protocolo.</param>
    public EmissorNFCe(X509Certificate2 certificado, SchemaHelper schemas, UfIBGE uf,
        TipoAmbiente ambiente, Uri autorizacao, Uri consultaQrCode, string consultaChave)
        : this(certificado, schemas, uf, ambiente, autorizacao, consultaQrCode, consultaChave, null)
    {
    }

    internal EmissorNFCe(X509Certificate2 certificado, SchemaHelper schemas, UfIBGE uf,
        TipoAmbiente ambiente, Uri autorizacao, Uri consultaQrCode, string consultaChave, HttpMessageHandler? transporte)
        : base(certificado ?? throw new ArgumentNullException(nameof(certificado)),
            schemas ?? throw new ArgumentNullException(nameof(schemas)))
    {
        if (!certificado.HasPrivateKey)
            throw new ArgumentException("O certificado precisa ter chave privada.", nameof(certificado));
        if (!Enum.IsDefined(uf) || !Enum.IsDefined(ambiente))
            throw new ArgumentException("Informe uma UF e um ambiente válidos.");

        ValidarUrl(autorizacao, nameof(autorizacao), exigirHttps: true);
        ValidarUrl(consultaQrCode, nameof(consultaQrCode));
        ArgumentException.ThrowIfNullOrWhiteSpace(consultaChave);
        var enderecoConsulta = consultaChave.Contains("://", StringComparison.Ordinal)
            ? consultaChave
            : "https://" + consultaChave;
        if (consultaChave.Length is < 21 or > 85 || consultaChave.Any(char.IsWhiteSpace) ||
            !Uri.TryCreate(enderecoConsulta, UriKind.Absolute, out var uriConsulta))
            throw new ArgumentException("Informe o endereço oficial de consulta por chave da NFC-e.", nameof(consultaChave));
        ValidarUrl(uriConsulta, nameof(consultaChave));
        this.autorizacao = autorizacao;
        this.consultaQrCode = consultaQrCode;
        this.consultaChave = consultaChave;
        codigoUf = ((int)uf).ToString(CultureInfo.InvariantCulture);
        codigoAmbiente = ((int)ambiente).ToString(CultureInfo.InvariantCulture);

        http = new HttpClient(transporte ?? CriarTransporte(certificado))
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    /// <summary>
    /// Recebe NFe sem assinatura e com infNFe completo, inclusive a chave de acesso em Id.
    /// Retorna o lote assinado para persistência antes da transmissão.
    /// </summary>
    public string PrepararLote(string xmlNFCe, string idLote)
    {
        if (idLote is null || !Regex.IsMatch(idLote, @"\A[0-9]{1,15}\z"))
            throw new ArgumentException("Informe um idLote de até 15 dígitos.", nameof(idLote));

        var nota = LerXml(xmlNFCe, preservarEspacos: false);
        var nfe = nota.DocumentElement!;
        var chave = ValidarIdentificacao(nfe);
        if (nfe.ChildNodes.OfType<XmlElement>().Count() != 1)
            throw new XmlException("Informe uma NFe contendo apenas infNFe, antes da assinatura.");

        var suplemento = nota.CreateElement("infNFeSupl", DEFAULT_NAMESPACE);
        var urlQrCode = consultaQrCode.AbsoluteUri.TrimEnd('?') + $"?p={chave}|3|{codigoAmbiente}";
        suplemento.AppendChild(CriarElemento(nota, "qrCode", urlQrCode));
        suplemento.AppendChild(CriarElemento(nota, "urlChave", consultaChave));
        nfe.AppendChild(suplemento);
        new XmlSign(clientCertificate).SignXml(nota, "#NFe" + chave);

        var lote = new XmlDocument();
        var envio = CriarElemento(lote, "enviNFe");
        envio.SetAttribute("versao", Versao);
        lote.AppendChild(envio);
        envio.AppendChild(CriarElemento(lote, "idLote", idLote));
        envio.AppendChild(CriarElemento(lote, "indSinc", "1"));
        envio.AppendChild(lote.ImportNode(nfe, true));
        ValidateXmlFromSchemas(lote, WebServiceSchemas.enviNFe);
        return lote.OuterXml;
    }

    /// <summary>Transmite o lote persistido. Em falha de comunicação, consulte a chave antes de reenviar.</summary>
    public async Task<ResultadoNFCe> AutorizarAsync(string xmlLote, CancellationToken cancellationToken = default)
    {
        var lote = LerXml(xmlLote);
        var envio = lote.DocumentElement!;
        if (envio.LocalName != "enviNFe" || envio.NamespaceURI != DEFAULT_NAMESPACE ||
            envio.GetAttribute("versao") != Versao || Campo(envio, "indSinc") != "1" ||
            envio.ChildNodes.OfType<XmlElement>().Count(e => e.LocalName == "NFe") != 1)
            throw new XmlException("Informe um lote síncrono 4.00 com uma única NFC-e.");

        var nota = envio["NFe", DEFAULT_NAMESPACE] ?? throw new XmlException("NFC-e ausente no lote.");
        var chave = ValidarIdentificacao(nota);
        ValidateXmlFromSchemas(lote, WebServiceSchemas.enviNFe);

        using var requisicao = new HttpRequestMessage(HttpMethod.Post, autorizacao);
        requisicao.Content = new StringContent(
            $"""<Envelope xmlns="{Soap}"><Body><nfeDadosMsg xmlns="{Wsdl}">{envio.OuterXml}</nfeDadosMsg></Body></Envelope>""",
            Encoding.UTF8, "application/soap+xml");
        requisicao.Content.Headers.ContentType!.Parameters.Add(
            new NameValueHeaderValue("action", $"\"{Wsdl}/nfeAutorizacaoLote\""));

        using var resposta = await http.SendAsync(requisicao, cancellationToken).ConfigureAwait(false);
        resposta.EnsureSuccessStatusCode();
        var xml = LerXml(await resposta.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var corpo = xml["Envelope", Soap]?["Body", Soap];
        var retorno = corpo?["nfeResultMsg", Wsdl]?["retEnviNFe", DEFAULT_NAMESPACE]
            ?? throw new XmlException("Resposta SOAP sem retEnviNFe.");
        return InterpretarRetorno(nota, chave, retorno);
    }

    private ResultadoNFCe InterpretarRetorno(XmlElement nota, string chave, XmlElement retorno)
    {
        if (Campo(retorno, "tpAmb") != codigoAmbiente || retorno.GetAttribute("versao") != Versao)
            throw new XmlException("O ambiente ou a versão da resposta diverge do lote enviado.");

        var codigoLote = LerCodigo(retorno);
        var protocolo = retorno["protNFe", DEFAULT_NAMESPACE];
        var info = protocolo?["infProt", DEFAULT_NAMESPACE];
        int? codigoNota = info is null ? null : LerCodigo(info);
        var numero = info is null ? null : Campo(info, "nProt");
        string? xmlAutorizado = null;

        if (codigoLote == 104 && info is null)
            throw new XmlException("A SEFAZ processou o lote sem retornar o resultado da NFC-e.");
        if (info is not null && (Campo(info, "tpAmb") != codigoAmbiente || Campo(info, "chNFe") != chave))
            throw new XmlException("O protocolo retornado não corresponde à NFC-e enviada.");

        if (codigoLote == 104 && codigoNota is 100 or 150)
        {
            const string ds = "http://www.w3.org/2000/09/xmldsig#";
            var digest = nota["Signature", ds]?["SignedInfo", ds]?["Reference", ds]?["DigestValue", ds]?.InnerText;
            if (string.IsNullOrEmpty(digest) || Campo(info!, "digVal") != digest ||
                numero is null || !Regex.IsMatch(numero, @"\A(?:[0-9]{15}|[0-9]{17})\z"))
                throw new XmlException("O protocolo de autorização retornado está incompleto ou diverge da assinatura.");

            var processo = new XmlDocument();
            var raiz = CriarElemento(processo, "nfeProc");
            raiz.SetAttribute("versao", Versao);
            processo.AppendChild(raiz);
            raiz.AppendChild(processo.ImportNode(nota, true));
            raiz.AppendChild(processo.ImportNode(protocolo!, true));
            ValidateXmlFromSchemas(processo, WebServiceSchemas.procNFe);
            xmlAutorizado = processo.OuterXml;
        }

        return new ResultadoNFCe(chave, codigoLote, Campo(retorno, "xMotivo") ?? "",
            codigoNota, info is null ? null : Campo(info, "xMotivo"), numero, retorno.OuterXml, xmlAutorizado);
    }

    private string ValidarIdentificacao(XmlElement nota)
    {
        var inf = nota["infNFe", DEFAULT_NAMESPACE];
        var ide = inf?["ide", DEFAULT_NAMESPACE];
        var id = inf?.GetAttribute("Id");
        if (nota.LocalName != "NFe" || nota.NamespaceURI != DEFAULT_NAMESPACE || inf is null || ide is null ||
            inf.GetAttribute("versao") != Versao || id is null ||
            !Regex.IsMatch(id, @"\ANFe[0-9]{6}[0-9A-Z]{14}[0-9]{24}\z") ||
            id.Substring(3, 2) != codigoUf || id.Substring(23, 2) != "65" || id[37] != '1' ||
            Campo(ide, "cUF") != codigoUf || Campo(ide, "mod") != "65" ||
            Campo(ide, "tpEmis") != "1" || Campo(ide, "tpAmb") != codigoAmbiente)
            throw new XmlException("A NFC-e deve ser modelo 65, versão 4.00, emissão normal, com chave, UF e ambiente do emissor.");

        return id[3..];
    }

    private static XmlDocument LerXml(string xml, bool preservarEspacos = true)
    {
        using var texto = new StringReader(xml);
        using var reader = XmlReader.Create(texto, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 1024 * 1024
        });
        var documento = new XmlDocument { PreserveWhitespace = preservarEspacos };
        documento.Load(reader);
        return documento;
    }

    private static XmlElement CriarElemento(XmlDocument xml, string nome, string? valor = null)
    {
        var elemento = xml.CreateElement(nome, DEFAULT_NAMESPACE);
        if (valor is not null)
            elemento.InnerText = valor;
        return elemento;
    }

    private static string? Campo(XmlElement elemento, string nome) => elemento[nome, DEFAULT_NAMESPACE]?.InnerText;

    private static int LerCodigo(XmlElement elemento) =>
        int.TryParse(Campo(elemento, "cStat"), NumberStyles.None, CultureInfo.InvariantCulture, out var codigo)
            ? codigo
            : throw new XmlException("A resposta da SEFAZ não contém um cStat válido.");

    private static void ValidarUrl(Uri url, string parametro, bool exigirHttps = false)
    {
        ArgumentNullException.ThrowIfNull(url, parametro);
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttps && (exigirHttps || url.Scheme != Uri.UriSchemeHttp)) ||
            url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.Query.Trim('?').Length != 0)
            throw new ArgumentException("Informe uma URL oficial de NFC-e, sem parâmetros.", parametro);
    }

    private static HttpClientHandler CriarTransporte(X509Certificate2 certificado)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        handler.ClientCertificates.Add(certificado);
        return handler;
    }

    public void Dispose() => http.Dispose();
}
