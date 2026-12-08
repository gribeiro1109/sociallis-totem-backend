# Sociallis Totem Backend

API em C# e ASP.NET Core .NET 10 para o totem de doações. O serviço registra doações e acompanha pagamentos em crédito, débito e Pix. Também administra entidades, terminais, avisos e as duas imagens de programação de cada entidade. A equipe do totem pode integrar pelo contrato Shop com JWT ou pelos recursos específicos em `/api/v1`.

## Executar localmente

Instale o SDK .NET 10 para executar o projeto localmente.

```bash
dotnet restore --locked-mode
ASPNETCORE_ENVIRONMENT=Development DevelopmentDemo__Enabled=true \
  dotnet run --project src/Sociallis.Totem.Api --urls http://localhost:5080
```

Na demonstração, a API cria a entidade `1` e o terminal `demo`. Os endereços `/health/live`, `/health/ready` e `/openapi/v1.json` ficam disponíveis na mesma porta. O banco local fica em `src/Sociallis.Totem.Api/data/totem.db` por padrão.

| Acesso | Valor da demonstração |
| --- | --- |
| ID do parceiro Shop | `demo-shop` |
| Segredo do parceiro Shop | `demo-shop-sociallis-secret-local` |
| Código da loja Shop | `1` |
| Bearer do terminal | `demo-terminal-sociallis-token-local` |
| Bearer da ponte TEF | `demo-bridge-sociallis-token-local` |
| Bearer administrativo | `demo-admin-sociallis-token-local` |
| Bearer da compatibilidade legada | `demo-integration-sociallis-token-local` |

```bash
curl -sS http://localhost:5080/auth \
  -H 'Content-Type: application/json' \
  -d '{"idPartner":"demo-shop","secret":"demo-shop-sociallis-secret-local"}'
```

Envie o campo `token` da resposta em `Authorization: Bearer <token>` nas rotas Shop. A demonstração permite simular a ponte com requisições HTTP e dados fictícios. Veja o fluxo completo em [Integração da API](docs/integracao.md).

## Desenvolver e publicar

```bash
dotnet test Sociallis.Totem.slnx -c Release --no-restore
dotnet publish src/Sociallis.Totem.Api -c Release --no-restore -o artifacts/totem-api
```

O workflow do GitHub Actions restaura as dependências com os arquivos de lock, executa a suíte de testes e empacota o resultado do `dotnet publish`. O artefato roda com `dotnet Sociallis.Totem.Api.dll` em um host com o runtime ASP.NET Core 10. Defina o ambiente e a configuração de produção para o processo antes de iniciar.

O `Dockerfile` publica a mesma API. A imagem escuta na porta `8080` como usuário sem privilégios e armazena o SQLite em `/data/totem.db`. Monte um volume persistente em `/data` quando usar o contêiner em produção.

| Configuração | Uso |
| --- | --- |
| `Database__Path` | Caminho para o SQLite em armazenamento persistente. Exemplo `/var/lib/sociallis/totem.db`. |
| `Access__Keys__operacao__Token`, `Access__Keys__operacao__Role` | Configure ao menos uma credencial de papel `admin`. Use tokens aleatórios distintos com pelo menos 24 caracteres. |
| `Access__Keys__nome__TerminalId` | Obrigatório para credenciais de papel `terminal`, `bridge` ou `integration`. Deve corresponder ao ID cadastrado na API. |
| `Shop__Partners__<idPartner>__Secret`, `__TerminalId`, `__StoreCode` | Segredo e vínculo de cada parceiro Shop. `StoreCode` é o `cod_store` da integração. Cada variável usa o prefixo completo do parceiro. |
| `Shop__SigningKey` | Chave `HS256` em Base64, com pelo menos 32 bytes aleatórios. Gere com `openssl rand -base64 32`. Exigida quando há parceiros configurados. |
| `Shop__TokenLifetimeSeconds` | Vida do JWT em segundos, `900` por padrão. |
| `Payments__TempoLimiteSegundos`, `Payments__FusoHorario` | Padrões `240` e `America/Sao_Paulo`. O fuso define a data e hora fiscal entregues à ponte. |
| `Cors__AllowedOrigins__0` | Origem HTTPS exata, quando o navegador precisa buscar recursos públicos em outro domínio. |
| `ReverseProxy__KnownProxy` | IP do proxy reverso autorizado a enviar os cabeçalhos de encaminhamento fora do loopback. |
| `Sms__Enabled`, `Sms__Twilio__AccountSid`, `Sms__Twilio__AuthToken`, `Sms__Twilio__From` | Habilitam o envio opcional de comprovante por SMS com conta e remetente autorizados. Desabilitado por padrão. |

Guarde os valores de produção no gerenciador de segredos do ambiente. Use o segredo do parceiro e os tokens administrativos e TEF apenas em serviços confiáveis. Um frontend web pode consumir o contrato Shop por meio do servidor da equipe integradora, que mantém o segredo do parceiro fora do navegador.

Provisione cada entidade e terminal pela API administrativa. A configuração SiTef contém host, loja, identificador do terminal e operador homologados para a estação. Sirva a API por HTTPS. Faça backup consistente do SQLite, incluindo as transações em WAL, e proteja o volume e os backups que contêm CPF, telefone e comprovantes. A implantação documentada usa uma instância da API e banco em disco local persistente.

## Referências da implementação

- [Integração da API e da ponte SiTef](docs/integracao.md).
- A revisão do legado partiu de `codigo_fonte_totem/docs/evidencias/`, em especial `testes-preliminares.json`, `inventario.json` e `validacao-documentacao.json`, e das seções 4 a 7 de `docs/1_totem_ARQUITETURA.md`. O acervo fornecido contém o cliente que chama a API legada. Para migrar históricos, é necessário um export aprovado do banco de origem e seu mapeamento de IDs.
- As rotas Shop seguem o formato do exemplar para integração de pedidos. No domínio do totem, o pedido representa uma intenção de doação. [APIs para Shop](https://cookie-liver-e49.notion.site/APIS-PARA-SHOP-223834b5494f8082a092fcc06d9eb994)
