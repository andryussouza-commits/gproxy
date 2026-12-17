using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using GProxy.Interop;
using GProxy.Modelos;
using GProxy.Servicos;

namespace GProxy
{
    internal sealed class MainForm : Form
    {
        private static readonly Color CorFundo = Color.FromArgb(24, 26, 31);
        private static readonly Color CorPainel = Color.FromArgb(32, 35, 42);
        private static readonly Color CorInput = Color.FromArgb(40, 44, 52);
        private static readonly Color CorTexto = Color.FromArgb(230, 234, 240);
        private static readonly Color CorFraco = Color.FromArgb(150, 160, 175);
        private static readonly Color CorDestaque = Color.FromArgb(59, 130, 246);
        private static readonly Color CorVerde = Color.FromArgb(34, 197, 94);
        private static readonly Color CorVermelho = Color.FromArgb(239, 68, 68);

        private readonly Configuracao _cfg;
        private readonly Controlador _controlador;
        private readonly Telemetria _log;

        private readonly Label _lblStatus;
        private readonly CheckBox _chkFecharFalha;
        private readonly CheckBox _chkMonitor;
        private readonly CheckBox _chkJaAbertos;

        private readonly ListBox _lstRegras;
        private readonly TextBox _txtProcessoRegra;
        private readonly ComboBox _cmbModoRegra;
        private readonly TextBox _txtProxiesRegra;

        private readonly ListView _lvClientes;
        private readonly ListBox _lstLog;
        private readonly Button _btnTestar;
        private readonly NotifyIcon _tray;
        private readonly Timer _timerUi;
        private bool _sairDeVerdade;
        private bool _carregandoRegra;
        private string _ultimaAssinaturaUi = "";

        public MainForm(Configuracao cfg, Controlador controlador, Telemetria log, bool argMinimizado = false)
        {
            _cfg = cfg;
            _controlador = controlador;
            _log = log;

            Text = "GProxy v" + Program.Versao + " - Proxy Automático Leve";
            Size = new Size(960, 660);
            MinimumSize = new Size(800, 540);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = CorFundo;
            ForeColor = CorTexto;
            Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            // Topo
            var pnlTopo = new Panel { Dock = DockStyle.Top, Height = 44, Width = ClientSize.Width, BackColor = CorPainel, Padding = new Padding(12, 8, 12, 8) };
            var lblTitulo = new Label
            {
                Text = "GProxy v" + Program.Versao,
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                ForeColor = Color.White,
                AutoSize = true,
                Location = new Point(12, 10)
            };
            _lblStatus = new Label
            {
                Text = "Ativo",
                ForeColor = CorVerde,
                AutoSize = true,
                Location = new Point(12 + lblTitulo.PreferredWidth + 14, 14)
            };

            var btnBandeja = CriarBotao("Minimizar p/ Bandeja", CorInput, 140);
            btnBandeja.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBandeja.Location = new Point(pnlTopo.Width - 152, 8);
            btnBandeja.Click += delegate { IrParaBandeja(); };

            var btnLimparCaidos = CriarBotao("Limpar Caídos", CorInput, 110);
            btnLimparCaidos.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnLimparCaidos.Location = new Point(pnlTopo.Width - 268, 8);
            btnLimparCaidos.Click += delegate { _controlador.LimparProxiesCaidos(); };

            _btnTestar = CriarBotao("Testar Todos", CorDestaque, 110);
            _btnTestar.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnTestar.Location = new Point(pnlTopo.Width - 384, 8);
            _btnTestar.Click += async delegate { await TestarProxiesAsync(null); };

            pnlTopo.Controls.AddRange(new Control[] { lblTitulo, _lblStatus, _btnTestar, btnLimparCaidos, btnBandeja });

            // Barra de opções globais
            var pnlOpcoes = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = CorFundo, Padding = new Padding(12, 8, 12, 4) };
            _chkFecharFalha = new CheckBox
            {
                Text = "Fechar .exe se não conectar ou proxy cair",
                Checked = _cfg.FecharSeFalharOuCair,
                AutoSize = true,
                ForeColor = CorTexto,
                Location = new Point(12, 10)
            };
            _chkMonitor = new CheckBox
            {
                Text = "Monitorar saúde (" + _cfg.IntervaloSaudeSeg + "s)",
                Checked = _cfg.MonitorarSaude,
                AutoSize = true,
                ForeColor = CorTexto,
                Location = new Point(300, 10)
            };
            _chkJaAbertos = new CheckBox
            {
                Text = "Vincular clientes já abertos ao iniciar",
                Checked = _cfg.VincularClientesJaAbertos,
                AutoSize = true,
                ForeColor = CorTexto,
                Location = new Point(490, 10)
            };

            EventHandler aoMudarOpcao = delegate { SalvarOpcoesGlobais(); };
            _chkFecharFalha.CheckedChanged += aoMudarOpcao;
            _chkMonitor.CheckedChanged += aoMudarOpcao;
            _chkJaAbertos.CheckedChanged += aoMudarOpcao;

            pnlOpcoes.Controls.AddRange(new Control[] { _chkFecharFalha, _chkMonitor, _chkJaAbertos });

            // Log inferior
            var pnlLog = new Panel { Dock = DockStyle.Bottom, Height = 140, BackColor = CorPainel, Padding = new Padding(12, 6, 12, 8) };
            var lblLog = new Label { Text = "Registro de eventos", ForeColor = CorFraco, Dock = DockStyle.Top, Height = 20 };
            _lstLog = new ListBox
            {
                Dock = DockStyle.Fill,
                BackColor = CorFundo,
                ForeColor = CorTexto,
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            pnlLog.Controls.Add(_lstLog);
            pnlLog.Controls.Add(lblLog);

            // Centro dividido: Regras por .exe (esq) + Clientes (dir)
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                SplitterWidth = 6,
                BackColor = CorFundo
            };

            // Painel Esquerdo: Lista de .exe + editor da regra selecionada
            var pnlEsqTop = new Panel { Dock = DockStyle.Top, Height = 150, Padding = new Padding(12, 4, 6, 4) };
            var lblRegras = new Label { Text = "Regras por executável (.exe)", ForeColor = CorFraco, AutoSize = true, Location = new Point(12, 4) };

            _lstRegras = new ListBox
            {
                Location = new Point(12, 24),
                Width = 370,
                Height = 86,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = CorInput,
                ForeColor = CorTexto,
                BorderStyle = BorderStyle.FixedSingle,
                IntegralHeight = false
            };
            _lstRegras.SelectedIndexChanged += delegate { CarregarRegraSelecionada(); };

            var btnAddExe = CriarBotao("+ Adicionar .exe", CorDestaque, 120);
            btnAddExe.Location = new Point(12, 116);
            btnAddExe.Click += delegate { AdicionarNovaRegra(); };

            var btnRemExe = CriarBotao("Remover .exe", CorInput, 110);
            btnRemExe.Location = new Point(138, 116);
            btnRemExe.Click += delegate { RemoverRegraSelecionada(); };

            pnlEsqTop.Controls.AddRange(new Control[] { lblRegras, _lstRegras, btnAddExe, btnRemExe });

            // Editor da regra selecionada
            var pnlRegraEdit = new Panel { Dock = DockStyle.Top, Height = 86, Padding = new Padding(12, 4, 6, 4) };
            var lblProc = new Label { Text = "Executável:", ForeColor = CorFraco, AutoSize = true, Location = new Point(12, 8) };
            _txtProcessoRegra = new TextBox
            {
                Location = new Point(92, 5),
                Width = 195,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = CorInput,
                ForeColor = CorTexto,
                BorderStyle = BorderStyle.FixedSingle
            };

            var btnProcurarExe = CriarBotao("Escolher...", CorInput, 88);
            btnProcurarExe.Location = new Point(294, 4);
            btnProcurarExe.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnProcurarExe.Click += delegate { ProcurarExecutavel(); };

            var lblModo = new Label { Text = "Modo IP:", ForeColor = CorFraco, AutoSize = true, Location = new Point(12, 38) };
            _cmbModoRegra = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = CorInput,
                ForeColor = CorTexto,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(92, 34),
                Width = 290,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _cmbModoRegra.Items.AddRange(new object[]
            {
                "Compartilhar / Distribuir (permite repetir)",
                "Mesmo proxy para todo este .exe",
                "Exclusivo (1 proxy diferente por cliente)"
            });

            var lblProx = new Label { Text = "Proxies SOCKS5 deste .exe (um por linha):", ForeColor = CorFraco, AutoSize = true, Location = new Point(12, 66) };

            pnlRegraEdit.Controls.AddRange(new Control[] { lblProc, _txtProcessoRegra, btnProcurarExe, lblModo, _cmbModoRegra, lblProx });

            var pnlProxiesBot = new Panel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(12, 4, 6, 6) };
            var btnSalvarRegra = CriarBotao("Salvar Regra", CorDestaque, 110);
            btnSalvarRegra.Location = new Point(12, 4);
            btnSalvarRegra.Click += delegate { SalvarRegraAtual(); };
            var btnImportar = CriarBotao("Importar .txt", CorInput, 100);
            btnImportar.Location = new Point(128, 4);
            btnImportar.Click += delegate { ImportarTxtRegra(); };
            var btnTestarRegra = CriarBotao("Testar Este .exe", CorInput, 115);
            btnTestarRegra.Location = new Point(234, 4);
            btnTestarRegra.Click += async delegate { await TestarProxiesRegraAtualAsync(); };
            pnlProxiesBot.Controls.AddRange(new Control[] { btnSalvarRegra, btnImportar, btnTestarRegra });

            var pnlProxiesWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 2, 6, 4) };
            _txtProxiesRegra = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                WordWrap = false,
                AcceptsReturn = true,
                BackColor = CorInput,
                ForeColor = CorTexto,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9F)
            };
            pnlProxiesWrap.Controls.Add(_txtProxiesRegra);

            split.Panel1.Controls.Add(pnlProxiesWrap);
            split.Panel1.Controls.Add(pnlProxiesBot);
            split.Panel1.Controls.Add(pnlRegraEdit);
            split.Panel1.Controls.Add(pnlEsqTop);

            // Painel Direito: Clientes ativos
            var pnlCliTop = new Panel { Dock = DockStyle.Top, Height = 28, Padding = new Padding(6, 4, 12, 0) };
            var lblCli = new Label { Text = "Clientes detectados / ativos", ForeColor = CorFraco, AutoSize = true, Location = new Point(6, 6) };
            pnlCliTop.Controls.Add(lblCli);

            var pnlCliBot = new Panel { Dock = DockStyle.Bottom, Height = 36, Padding = new Padding(6, 4, 12, 6) };
            var btnFecharSel = CriarBotao("Fechar Selecionado", CorVermelho, 135);
            btnFecharSel.Location = new Point(6, 4);
            btnFecharSel.Click += delegate { FecharClienteSelecionado(); };
            pnlCliBot.Controls.Add(btnFecharSel);

            var pnlCliWrap = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 4, 12, 4) };
            _lvClientes = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                BackColor = CorInput,
                ForeColor = CorTexto,
                BorderStyle = BorderStyle.FixedSingle
            };
            typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .SetValue(_lvClientes, true, null);
            _lvClientes.Columns.Add("PID", 60);
            _lvClientes.Columns.Add("Cliente (.exe)", 135);
            _lvClientes.Columns.Add("Proxy Atribuído", 145);
            _lvClientes.Columns.Add("Conexões", 68);
            _lvClientes.Columns.Add("Status", 120);
            pnlCliWrap.Controls.Add(_lvClientes);

            split.Panel2.Controls.Add(pnlCliWrap);
            split.Panel2.Controls.Add(pnlCliBot);
            split.Panel2.Controls.Add(pnlCliTop);

            Controls.Add(split);
            Controls.Add(pnlOpcoes);
            Controls.Add(pnlTopo);
            Controls.Add(pnlLog);

            Load += delegate
            {
                try
                {
                    int w = split.ClientSize.Width;
                    if (w > 640)
                    {
                        split.Panel1MinSize = 320;
                        split.Panel2MinSize = 320;
                        split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(395, w - split.Panel2MinSize));
                    }
                }
                catch { }
            };

            // Bandeja
            var menuTray = new ContextMenuStrip();
            menuTray.Items.Add("Abrir GProxy", null, delegate { RestaurarDaBandeja(); });
            menuTray.Items.Add("Sair (fecha clientes)", null, delegate
            {
                _sairDeVerdade = true;
                Close();
            });

            _tray = new NotifyIcon
            {
                Text = "GProxy v" + Program.Versao + " - Ativo",
                Icon = Icon ?? SystemIcons.Shield,
                Visible = true,
                ContextMenuStrip = menuTray
            };
            _tray.DoubleClick += delegate { RestaurarDaBandeja(); };

            foreach (string l in _log.ObterLinhas())
                _lstLog.Items.Add(l);
            if (_lstLog.Items.Count > 0)
                _lstLog.TopIndex = _lstLog.Items.Count - 1;

            _log.NovaLinha += delegate(string linha)
            {
                if (IsDisposed) return;
                try
                {
                    BeginInvoke(new Action(delegate()
                    {
                        if (IsDisposed) return;
                        _lstLog.Items.Add(linha);
                        while (_lstLog.Items.Count > 150) _lstLog.Items.RemoveAt(0);
                        _lstLog.TopIndex = _lstLog.Items.Count - 1;
                    }));
                }
                catch { }
            };

            _controlador.Mudou += delegate()
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action(AtualizarListaClientes)); } catch { }
            };

            _timerUi = new Timer { Interval = 3000 };
            _timerUi.Tick += delegate { AtualizarListaClientes(); };
            _timerUi.Start();

            AtualizarListaRegras(0);
            AtualizarListaClientes();

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!_sairDeVerdade && e.CloseReason == CloseReason.UserClosing)
                {
                    var resp = MessageBox.Show(
                        "Deseja encerrar o GProxy?\n(Todos os clientes vinculados serão fechados para não vazar seu IP real)\n\nClique em Não para apenas minimizar na bandeja.",
                        "GProxy", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (resp == DialogResult.No)
                    {
                        e.Cancel = true;
                        IrParaBandeja();
                        return;
                    }
                }
                _timerUi.Stop();
                _tray.Visible = false;
                _tray.Dispose();
            };

            Resize += delegate
            {
                if (WindowState == FormWindowState.Minimized)
                    IrParaBandeja();
            };

            if (_cfg.IniciarMinimizado || argMinimizado)
            {
                Shown += delegate { IrParaBandeja(); };
            }
        }

        private static Button CriarBotao(string texto, Color cor, int largura)
        {
            var btn = new Button
            {
                Text = texto,
                Width = largura,
                Height = 27,
                FlatStyle = FlatStyle.Flat,
                BackColor = cor,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }

        private void IrParaBandeja()
        {
            _timerUi.Stop();
            Hide();
            ShowInTaskbar = false;
            Kernel32.EnxugarMemoria();
        }

        private void RestaurarDaBandeja()
        {
            Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
            _timerUi.Start();
            AtualizarListaClientes();
        }

        private static int ModoParaIndice(string modo)
        {
            if (string.Equals(modo, "MesmoPorExe", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(modo, "Exclusivo", StringComparison.OrdinalIgnoreCase)) return 2;
            return 0;
        }

        private static string IndiceParaModo(int idx)
        {
            if (idx == 1) return "MesmoPorExe";
            if (idx == 2) return "Exclusivo";
            return "DistribuirRepetindo";
        }

        private static string NomeCurtoModo(string modo)
        {
            if (string.Equals(modo, "MesmoPorExe", StringComparison.OrdinalIgnoreCase)) return "Mesmo proxy";
            if (string.Equals(modo, "Exclusivo", StringComparison.OrdinalIgnoreCase)) return "Exclusivo";
            return "Compartilhar";
        }

        private void AtualizarListaRegras(int indiceSelecionar)
        {
            _carregandoRegra = true;
            try
            {
                _lstRegras.Items.Clear();
                for (int i = 0; i < _cfg.Regras.Count; i++)
                {
                    var r = _cfg.Regras[i];
                    int qtd = r.Proxies != null ? r.Proxies.Count : 0;
                    _lstRegras.Items.Add(string.Format("{0}  [{1} {2} · {3}]",
                        r.Processo, qtd, qtd == 1 ? "proxy" : "proxies", NomeCurtoModo(r.Modo)));
                }
                if (_lstRegras.Items.Count > 0)
                {
                    int idx = Math.Max(0, Math.Min(indiceSelecionar, _lstRegras.Items.Count - 1));
                    _lstRegras.SelectedIndex = idx;
                }
            }
            finally
            {
                _carregandoRegra = false;
            }
            CarregarRegraSelecionada();
        }

        private void CarregarRegraSelecionada()
        {
            if (_carregandoRegra) return;
            int idx = _lstRegras.SelectedIndex;
            if (idx < 0 || idx >= _cfg.Regras.Count) return;

            var r = _cfg.Regras[idx];
            _txtProcessoRegra.Text = r.Processo;
            _cmbModoRegra.SelectedIndex = ModoParaIndice(r.Modo);
            _txtProxiesRegra.Text = r.Proxies != null ? string.Join(Environment.NewLine, r.Proxies) : "";
        }

        private void AdicionarNovaRegra()
        {
            string nome = PedirNomeExe();
            if (string.IsNullOrWhiteSpace(nome)) return;
            string proc = Configuracao.NormalizarProcesso(nome);
            if (proc.Length == 0) return;

            int existente = _cfg.Regras.FindIndex(r => string.Equals(r.Processo, proc, StringComparison.OrdinalIgnoreCase));
            if (existente >= 0)
            {
                _lstRegras.SelectedIndex = existente;
                _log.Registrar("Info", proc + " já está na lista de regras.");
                return;
            }

            _cfg.Regras.Add(new RegraExeCfg
            {
                Processo = proc,
                Modo = "Exclusivo",
                Proxies = new List<string>()
            });
            _cfg.Salvar();
            AtualizarListaRegras(_cfg.Regras.Count - 1);
            _controlador.RecarregarRegras();
            _log.Registrar("Info", "Regra adicionada para " + proc + ". Cole os proxies e clique em Salvar Regra.");
        }

        private string PedirNomeExe()
        {
            using (var dlg = new Form
            {
                Text = "Adicionar executável",
                Size = new Size(380, 150),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = CorPainel,
                ForeColor = CorTexto
            })
            {
                var lbl = new Label { Text = "Nome do processo (ex: aoin2.exe):", Location = new Point(14, 14), AutoSize = true };
                var txt = new TextBox
                {
                    Location = new Point(14, 38),
                    Width = 245,
                    BackColor = CorInput,
                    ForeColor = CorTexto,
                    BorderStyle = BorderStyle.FixedSingle
                };
                var btnArq = CriarBotao("Procurar", CorInput, 82);
                btnArq.Location = new Point(266, 36);
                btnArq.Click += delegate
                {
                    using (var ofd = new OpenFileDialog { Filter = "Executáveis (*.exe)|*.exe" })
                    {
                        if (ofd.ShowDialog(dlg) == DialogResult.OK)
                            txt.Text = Path.GetFileName(ofd.FileName);
                    }
                };
                var btnOk = CriarBotao("Adicionar", CorDestaque, 95);
                btnOk.Location = new Point(158, 76);
                btnOk.DialogResult = DialogResult.OK;
                var btnCancel = CriarBotao("Cancelar", CorInput, 85);
                btnCancel.Location = new Point(260, 76);
                btnCancel.DialogResult = DialogResult.Cancel;

                dlg.Controls.AddRange(new Control[] { lbl, txt, btnArq, btnOk, btnCancel });
                dlg.AcceptButton = btnOk;
                dlg.CancelButton = btnCancel;
                return dlg.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
            }
        }

        private void RemoverRegraSelecionada()
        {
            int idx = _lstRegras.SelectedIndex;
            if (idx < 0 || idx >= _cfg.Regras.Count) return;
            if (_cfg.Regras.Count == 1)
            {
                MessageBox.Show("Mantenha pelo menos uma regra na lista.", "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string nome = _cfg.Regras[idx].Processo;
            if (MessageBox.Show("Remover a regra de " + nome + "?\n(Clientes abertos desse .exe serão fechados)", "GProxy",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            _cfg.Regras.RemoveAt(idx);
            _cfg.Salvar();
            AtualizarListaRegras(Math.Max(0, idx - 1));
            _controlador.RecarregarRegras();
        }

        private void ProcurarExecutavel()
        {
            using (var ofd = new OpenFileDialog { Filter = "Executáveis (*.exe)|*.exe" })
            {
                if (ofd.ShowDialog(this) == DialogResult.OK)
                    _txtProcessoRegra.Text = Path.GetFileName(ofd.FileName);
            }
        }

        private void SalvarOpcoesGlobais()
        {
            _cfg.FecharSeFalharOuCair = _chkFecharFalha.Checked;
            _cfg.MonitorarSaude = _chkMonitor.Checked;
            _cfg.VincularClientesJaAbertos = _chkJaAbertos.Checked;
            _cfg.Salvar();
            if (_cfg.VincularClientesJaAbertos)
                _controlador.ReavaliarJaAbertos();
        }

        private void SalvarRegraAtual()
        {
            int idx = _lstRegras.SelectedIndex;
            if (idx < 0 || idx >= _cfg.Regras.Count) return;

            string proc = Configuracao.NormalizarProcesso(_txtProcessoRegra.Text);
            if (proc.Length == 0)
            {
                MessageBox.Show("Informe o nome do executável (ex: Ragexe.exe ou aoin2.exe).", "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Evita duplicidade de nome em outra posição
            int outro = _cfg.Regras.FindIndex(r => string.Equals(r.Processo, proc, StringComparison.OrdinalIgnoreCase));
            if (outro >= 0 && outro != idx)
            {
                MessageBox.Show("Já existe outra regra para " + proc + ".", "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var linhas = _txtProxiesRegra.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();

            int validos = 0, invalidos = 0;
            foreach (string l in linhas)
            {
                ProxyCfg px;
                string err;
                if (TextoProxy.TentarLer(l, out px, out err)) validos++;
                else invalidos++;
            }

            var regra = _cfg.Regras[idx];
            regra.Processo = proc;
            regra.Modo = IndiceParaModo(_cmbModoRegra.SelectedIndex);
            regra.Proxies = linhas;

            _cfg.Salvar();
            AtualizarListaRegras(idx);
            _controlador.RecarregarRegras();

            _log.Registrar("Info", string.Format("Regra '{0}' salva ({1}): {2} proxy(s) válido(s), {3} inválido(s).",
                proc, NomeCurtoModo(regra.Modo), validos, invalidos));
        }

        private void ImportarTxtRegra()
        {
            using (var dlg = new OpenFileDialog { Filter = "Arquivos de texto (*.txt)|*.txt|Todos (*.*)|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _txtProxiesRegra.Text = File.ReadAllText(dlg.FileName);
                SalvarRegraAtual();
            }
        }

        private async Task TestarProxiesRegraAtualAsync()
        {
            SalvarRegraAtual();
            int idx = _lstRegras.SelectedIndex;
            if (idx < 0 || idx >= _cfg.Regras.Count) return;

            var proxies = new List<ProxyCfg>();
            foreach (string linha in _cfg.Regras[idx].Proxies)
            {
                ProxyCfg px;
                string err;
                if (TextoProxy.TentarLer(linha, out px, out err))
                    proxies.Add(px);
            }
            await TestarProxiesAsync(proxies);
        }

        private async Task TestarProxiesAsync(List<ProxyCfg> listaEspecifica)
        {
            var lista = listaEspecifica ?? _controlador.ObterTodosProxiesUnicos();
            if (lista.Count == 0)
            {
                MessageBox.Show("Adicione pelo menos um proxy SOCKS5 válido antes de testar.", "GProxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _btnTestar.Enabled = false;
            _btnTestar.Text = "Testando...";
            _log.Registrar("Info", "Testando " + lista.Count + " proxy(s)...");
            try
            {
                var resultados = await TesteProxy.TestarListaAsync(lista, false, null);
                int ok = resultados.Count(r => r.Online);
                int fail = resultados.Count - ok;
                _log.Registrar("Info", string.Format("Teste finalizado: {0} online, {1} falharam.", ok, fail));
                foreach (var r in resultados.Where(x => !x.Online))
                {
                    _log.Registrar("Aviso", "Falhou " + r.Proxy.Chave + ": " + r.Erro);
                }
            }
            finally
            {
                _btnTestar.Enabled = true;
                _btnTestar.Text = "Testar Todos";
            }
        }

        private void FecharClienteSelecionado()
        {
            if (_lvClientes.SelectedItems.Count == 0) return;
            uint pid = (uint)_lvClientes.SelectedItems[0].Tag;
            _controlador.FecharCliente(pid);
        }

        private void AtualizarListaClientes()
        {
            if (!Visible) return;

            var clientes = _controlador.ObterClientesAtivos();
            long memMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
            _lblStatus.Text = string.Format("Ativo · {0} cliente(s) · {1} regra(s) · {2} MB RAM",
                clientes.Count, _cfg.Regras.Count, memMb);
            _tray.Text = string.Format("GProxy v{0} - {1} cliente(s)", Program.Versao, clientes.Count);

            var sb = new System.Text.StringBuilder(clientes.Count * 40);
            for (int i = 0; i < clientes.Count; i++)
            {
                var c = clientes[i];
                sb.Append(c.PidRaiz).Append('|').Append(c.NomeExe).Append('|').Append(c.JaEstavaAberto)
                  .Append('|').Append(c.ProxyChave).Append('|').Append(c.ConexoesAtivas).Append('|').Append(c.Status).Append(';');
            }
            string assinatura = sb.ToString();
            if (assinatura == _ultimaAssinaturaUi) return;
            _ultimaAssinaturaUi = assinatura;

            _lvClientes.BeginUpdate();
            try
            {
                _lvClientes.Items.Clear();
                foreach (var c in clientes)
                {
                    var item = new ListViewItem(c.PidRaiz.ToString());
                    item.SubItems.Add(c.NomeExe + (c.JaEstavaAberto ? " (prévio)" : ""));
                    item.SubItems.Add(c.ProxyChave);
                    item.SubItems.Add(c.ConexoesAtivas.ToString());
                    item.SubItems.Add(c.Status);
                    item.Tag = c.PidRaiz;
                    _lvClientes.Items.Add(item);
                }
            }
            finally
            {
                _lvClientes.EndUpdate();
            }
        }
    }
}
