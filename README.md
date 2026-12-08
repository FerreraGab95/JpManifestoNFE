# JpManifestoNFE
Biblioteca .NET para distribuição e manifestação de NF-e e autorização de NFC-e.

## Autorização online de NFC-e

`EmissorNFCe` usa o serviço `NFeAutorizacao4` em modo síncrono, com uma NFC-e modelo 65 por lote e QR Code versão 3. O exemplo usa a homologação do Rio de Janeiro pela SVRS. Para outra UF ou produção, use os endereços oficiais do autorizador e de consulta daquele ambiente.

```csharp
using JpManifestoNFE;
using JpManifestoNFE.EmissaoNFCe;

using var emissor = new EmissorNFCe(
    certificado, new SchemaHelper(diretorioSchemas),
    UfIBGE.Rio_De_Janeiro, TipoAmbiente.Homologacao,
    new Uri("https://nfce-homologacao.svrs.rs.gov.br/ws/NfeAutorizacao/NFeAutorizacao4.asmx"),
    new Uri("https://consultadfe.fazenda.rj.gov.br/consultaNFCe/QRCode"),
    "www.fazenda.rj.gov.br/nfce/consulta");

var lote = emissor.PrepararLote(xmlNFCeSemAssinatura, idLote);
// Persista a chave e o lote assinado antes da transmissão.
ResultadoNFCe resultado = await emissor.AutorizarAsync(lote, cancellationToken);
// Persista o retorno e, em caso de autorização, o resultado.XmlAutorizado.
```

O aplicativo fornece o certificado digital com chave privada e o XML `NFe` 4.00 contendo `infNFe` com a chave de acesso no atributo `Id`. O XML de entrada deve conter os dados da venda, do emitente, dos itens, da tributação, dos totais e dos pagamentos. Separe os pacotes de schemas por versão e forneça o pacote oficial vigente com `enviNFe_v4.00.xsd`, `procNFe_v4.00.xsd` e suas dependências.

Emita o campo `urlChave` com o endereço publicado para a UF. No RJ ele é publicado sem protocolo. No Windows, carregue o PFX com o armazenamento padrão da chave ao usá-lo na autenticação TLS. O armazenamento efêmero não funcionou no teste com a SVRS.

Quando o pacote oficial de atualização trouxer apenas o leiaute e suas dependências, mantenha também os XSD de entrada `enviNFe_v4.00.xsd` e `procNFe_v4.00.xsd` da versão 4.00 no mesmo diretório. Eles incluem o leiaute atualizado.

Use `Autorizada` para confirmar a emissão. O código 104 indica o processamento do lote e o resultado da nota vem em `CodigoNota` e `MotivoNota`. Em caso de timeout ou falha de comunicação, consulte a chave no autorizador antes de retransmitir ou emitir outra NFC-e para a mesma venda. Preserve o XML assinado e, após a confirmação, arquive o `nfeProc`.

A integração com o PDV fica responsável por gerar o XML fiscal, controlar série e numeração, guardar documentos, disponibilizar o DANFE e acionar os fluxos de consulta, cancelamento e contingência.

[Manual da NFC-e da SEFAZ-RJ](https://portal.fazenda.rj.gov.br/dfe/wp-content/uploads/sites/17/2023/01/DF-e_NFC-e.pdf#page=34) · [Schemas oficiais](https://www.nfe.fazenda.gov.br/portal/listaConteudo.aspx?tipoConteudo=BMPFMBoln3w%3D)
