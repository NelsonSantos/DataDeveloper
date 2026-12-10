# TODOs

- [x] Splash screen
- [x] Help/About
- [x] Implementar edicao dos registros
- [x] Criar insightWindow das functions
- [ ] Mudar o esquema de cores do editor dinamicamente
- [ ] Debug de procedures
- [ ] Edicao de estrutura tabelas
- [x] Implementar visualizacao de tabelas tipo fluxograma
- [ ] Ferramenta de backup
- [ ] Ferramenta de transfer de estrutura/dados
- [ ] MCP client/server (o app já tem um servidor MCP local com `list_tables` e `describe_table`, usado só pelo assistente)
- [x] Commit/rollback
- [ ] Export CSV/JSON
- [x] Criar menu Edit: copy/paste/undo/redo/find/replace/upper/lower/beatify/indent/unindent
- [x] Resolver menus nativos
- [x] Implementar editor de colunas avançado (Json, Xml)
- [ ] Implementar editor de colunas avançado (Imagen, etc)
- [x] Validar a melhor forma de licença do software
- [x] Colocar um disclaimer de uso de software livre, indicando que o software é livre e que não há garantias de qualquer tipo.
- [ ] Colocar licença de recursos usados no software/mencionar os autores (XPTable, etc)

# FIXs

- [x] Fazer o progressbar de load ser exibido a cada execução proxima pagina ou de listar até o final
- [x] Colocar um botão de stop para interromper o load de pagina de registros
- [x] Validar o botão do stop da query para rodar assincrono e poder ser clicado
- [x] Trocar fontAwesome por material-icons

# Débitos técnicos

Objetos específicos de cada banco para a árvore de conexão. Cada item entra só nos bancos que o suportam, com listagem, "DDL Create" e testes desses bancos.

- [x] Sequences (SQL Server, Oracle, PostgreSQL)
- [ ] Sequences no MariaDB 10.3+ (conexão MySQL; a pasta depende da versão do servidor)
- [ ] Materialized Views, com Columns e script de refresh (Oracle, PostgreSQL)
- [ ] Packages, com as procedures e functions internas e seus parâmetros (Oracle)
- [x] Synonyms (SQL Server, Oracle)
- [ ] Triggers em views, `INSTEAD OF` (SQL Server, Oracle, PostgreSQL, SQLite)
- [ ] Enums, Domains e Extensions (PostgreSQL)
- [ ] Events (MySQL, MariaDB)
- [ ] Tipos definidos pelo usuário (SQL Server, Oracle, PostgreSQL)
- [ ] Jobs e Linked Servers (SQL Server; objetos do servidor, não do banco)

Layout do Dock (branch `feature/dock-evaluation`). Salvar junto do JSON de sessão de cada conexão (`SessionTabStore`), sem SQLite.

- [x] Persistir por conexão a largura do Schema Explorer e se ele está recolhido
- [x] Persistir por query a altura do painel Results e se ele está recolhido

Npgsql 10. O projeto está no Npgsql 9. No 10, as colunas `date` e `time` do PostgreSQL passam a ser lidas como `DateOnly` e `TimeOnly` (antes `DateTime` e `TimeSpan`), e a grade só trata `DateTime`/`DateTimeOffset`.

- [ ] Tratar `DateOnly` e `TimeOnly` na grade (formatação, editor, cópia, exportação e gravação na edição de dados) antes de atualizar
- [ ] Atualizar para o Npgsql 10 e validar com os testes de integração do PostgreSQL

Assistente de IA.

- [x] Idioma da resposta: a regra passou a abrir o prompt fixo e a mensagem do usuário ganhou o rótulo `User message:` quando vai depois da estrutura das tabelas. Na CLI, a pergunta em inglês com tabelas `teste` foi de 0/4 para 7/8 respostas em inglês, e a pergunta em português continuou em português (4/4); é uma regra para o modelo, então ainda pode errar
- [ ] Idioma da resposta, se ainda errar: configuração de idioma nas Preferências e pedidos prontos do app (Explain, Fix, Optimize, erro) no idioma da interface
- [ ] Anexar arquivos e imagens na pasta da conexão (`ai-sessions/<id>`) com `Read` restrito, validando que a restrição se mantém
- [x] Avisar antes de inserir no editor um SQL destrutivo sugerido pela IA (DROP, TRUNCATE, DELETE/UPDATE sem WHERE, ALTER TABLE ... DROP)
- [ ] Estender o aviso de SQL destrutivo ao que o usuário digita e executa (hoje só vale para o que vem da IA)
- [ ] Anexar definições de procedures, functions e views, e diagnósticos somente leitura (sessões bloqueadas, queries lentas, índices ausentes, planos) para os cinco bancos
- [x] "Try again" no último erro (ou depois de Stop): reenvia a mesma mensagem e anexos sem duplicar; a estrutura que foi numa chamada sem resposta é enviada de novo
- [ ] "Try again" depois de trocar de chat ou reabrir o app (os anexos da mensagem que falhou ficam só em memória); botão "Sign in" em erro de autenticação
- [x] Codex e Gemini (pelo Antigravity), com escolha de provider e modelo por chat
- [ ] Anexo de imagens, janela flutuante e arrastar objetos do Schema Explorer para o chat
- [ ] Enxergar os outros schemas nos bancos além do SQL Server (#148)
- [ ] Ferramentas para descrever views, procedures e functions (#128), índices e relacionamentos (#129) e inserir script no editor (#130)
- [ ] Antigravity: validar o login por código numa máquina sem login, o hook no Windows e no Linux, e revisar os termos do Google antes do release
- [ ] Busca na web opcional (hoje desligada em todos os providers)
- [x] Porcentagem de uso da sessão e da semana, lida das CLIs sem enviar mensagem
