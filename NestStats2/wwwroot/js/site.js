(() => {
    const bootstrapNode = document.getElementById("dashboard-bootstrap");
    if (!bootstrapNode) {
        return;
    }

    let bootstrap;
    try {
        bootstrap = JSON.parse(bootstrapNode.textContent || "{}");
    } catch (error) {
        console.error("Dashboard bootstrap parse error", error);
        return;
    }

    if (typeof Chart === "undefined") {
        return;
    }

    const timeline = bootstrap.charts?.timeline ?? [];
    const history = bootstrap.charts?.history ?? [];
    const refreshSeconds = Number(bootstrap.refreshSeconds ?? 15);
    const wattMaxKw = Number(bootstrap.wattMaxKw ?? 16);
    const installedPvKw = Number(bootstrap.installedPvKw ?? 10);
    const relayChannelCount = Number(bootstrap.relayChannelCount ?? 8);

    let overviewChart = null;
    let historyChart = null;
    let overviewMode = "balance";
    let historyWindow = "7";

    const clamp = (value, min, max) => Math.min(Math.max(Number(value) || 0, min), max);
    const asNumber = (value) => (Number.isFinite(Number(value)) ? Number(value) : 0);
    const kw = (value) => `${asNumber(value).toFixed(2)} kW`;
    const pct = (value, decimals = 0) => `${asNumber(value).toFixed(decimals)} %`;

    const setText = (id, value) => {
        const node = document.getElementById(id);
        if (node) {
            node.textContent = value;
        }
    };

    const setWidth = (id, percentage) => {
        const node = document.getElementById(id);
        if (node) {
            node.style.width = `${clamp(percentage, 0, 100)}%`;
        }
    };

    const setFlowLink = (id, active, reverse = false) => {
        const node = document.getElementById(id);
        if (!node) {
            return;
        }

        node.classList.toggle("flow-link--active", Boolean(active));
        node.classList.toggle("flow-link--reverse", Boolean(reverse));
    };

    const formatTimestamp = (value) => {
        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            return "Bez casu";
        }

        return `${date.toLocaleDateString("sk-SK")} ${date.toLocaleTimeString("sk-SK")}`;
    };

    const getHistorySlice = () => {
        if (historyWindow === "all") {
            return history;
        }

        const take = Number(historyWindow);
        if (!Number.isFinite(take) || take <= 0) {
            return history;
        }

        return history.slice(Math.max(0, history.length - take));
    };

    const flowDirectionLabel = (gridKw) => {
        if (gridKw > 0.15) {
            return "Export do siete";
        }

        if (gridKw < -0.15) {
            return "Import zo siete";
        }

        return "Takmer nulovy tok";
    };

    const batteryModeLabel = (batteryKw) => {
        if (batteryKw > 0.15) {
            return "nabija sa";
        }

        if (batteryKw < -0.15) {
            return "vybija sa";
        }

        return "stabilna";
    };

    const renderRelayChips = (relayStates) => {
        const container = document.getElementById("relay-grid-live");
        if (!container || !Array.isArray(relayStates) || relayStates.length === 0) {
            return;
        }

        container.innerHTML = relayStates.map((relay) => {
            const powerKw = asNumber(relay.powerKw);
            const loadPct = clamp(relay.loadPercentage, 0, 100);
            const isOn = Boolean(relay.isOn);
            const modeLabel = relay.mode === "variable" ? "modulacia" : "stav";

            return `
                <article class="relay-chip ${isOn ? "is-on" : ""}">
                    <span>${relay.name}</span>
                    <strong>${powerKw.toFixed(2)} kW</strong>
                    <small>${relay.detail ?? ""}</small>
                    <div class="relay-chip__track">
                        <span style="width:${loadPct}%"></span>
                    </div>
                    <em>${loadPct.toFixed(1)} % ${modeLabel}</em>
                </article>
            `;
        }).join("");
    };

    const gradient = (chart, from, to) => {
        const { ctx, chartArea } = chart;
        if (!chartArea) {
            return from;
        }

        const fill = ctx.createLinearGradient(0, chartArea.top, 0, chartArea.bottom);
        fill.addColorStop(0, from);
        fill.addColorStop(1, to);
        return fill;
    };

    const datasetLine = (label, values, borderColor, topFill, bottomFill, extra = {}) => ({
        label,
        data: values,
        borderColor,
        backgroundColor: (context) => gradient(context.chart, topFill, bottomFill),
        pointRadius: 0,
        pointHoverRadius: 4,
        borderWidth: 2.5,
        tension: 0.35,
        fill: true,
        ...extra
    });

    const datasetPlainLine = (label, values, borderColor, extra = {}) => ({
        label,
        data: values,
        borderColor,
        backgroundColor: borderColor,
        pointRadius: 0,
        pointHoverRadius: 4,
        borderWidth: 2.2,
        tension: 0.35,
        fill: false,
        ...extra
    });

    const defaultChartOptions = {
        responsive: true,
        maintainAspectRatio: false,
        interaction: {
            mode: "index",
            intersect: false
        },
        animation: {
            duration: 350
        },
        plugins: {
            legend: {
                position: "bottom",
                labels: {
                    usePointStyle: true,
                    boxWidth: 10,
                    padding: 18
                }
            },
            tooltip: {
                backgroundColor: "rgba(24,33,31,0.92)",
                titleColor: "#f8fafc",
                bodyColor: "#f8fafc",
                padding: 14,
                callbacks: {
                    label(context) {
                        const axis = context.dataset.yAxisID;
                        const value = asNumber(context.parsed.y);

                        if (axis === "y1") {
                            return `${context.dataset.label}: ${value.toFixed(1)} %`;
                        }

                        if (axis === "y2") {
                            return `${context.dataset.label}: ${value.toFixed(0)}`;
                        }

                        return `${context.dataset.label}: ${value.toFixed(2)} kW`;
                    }
                }
            }
        },
        scales: {
            x: {
                grid: { color: "rgba(24,33,31,0.05)" },
                ticks: { color: "#66726f", maxRotation: 0 }
            },
            y: {
                grid: { color: "rgba(24,33,31,0.06)" },
                ticks: {
                    color: "#66726f",
                    callback(value) {
                        return `${value} kW`;
                    }
                }
            }
        }
    };

    const buildOverviewConfig = () => {
        if (overviewMode === "hardware") {
            return {
                type: "line",
                datasets: [
                    datasetLine(
                        "MPPT 1",
                        timeline.map((point) => point.mppt1Kw),
                        "#d97706",
                        "rgba(217,119,6,0.28)",
                        "rgba(217,119,6,0.02)"
                    ),
                    datasetLine(
                        "MPPT 2",
                        timeline.map((point) => point.mppt2Kw),
                        "#f59e0b",
                        "rgba(245,158,11,0.24)",
                        "rgba(245,158,11,0.02)"
                    ),
                    datasetPlainLine(
                        "Menic",
                        timeline.map((point) => point.inverterKw),
                        "#18211f"
                    ),
                    datasetPlainLine(
                        "Batéria",
                        timeline.map((point) => point.batteryKw),
                        "#7c3aed"
                    ),
                    datasetPlainLine(
                        "SOC",
                        timeline.map((point) => point.soC),
                        "#4f46e5",
                        { yAxisID: "y1", borderDash: [6, 4] }
                    )
                ],
                options: {
                    ...defaultChartOptions,
                    scales: {
                        ...defaultChartOptions.scales,
                        y1: {
                            display: true,
                            position: "right",
                            grid: { drawOnChartArea: false },
                            ticks: {
                                color: "#66726f",
                                callback(value) {
                                    return `${value} %`;
                                }
                            }
                        }
                    }
                }
            };
        }

        if (overviewMode === "quality") {
            return {
                type: "line",
                datasets: [
                    {
                        type: "bar",
                        label: "Aktivne SSR",
                        data: timeline.map((point) => point.relaysOn),
                        backgroundColor: "rgba(15,118,110,0.25)",
                        borderRadius: 10,
                        yAxisID: "y2"
                    },
                    datasetPlainLine(
                        "SOC",
                        timeline.map((point) => point.soC),
                        "#4f46e5",
                        { yAxisID: "y1" }
                    ),
                    datasetPlainLine(
                        "PV saturacia",
                        timeline.map((point) => point.pvSaturationPct),
                        "#d97706",
                        { yAxisID: "y1" }
                    ),
                    datasetPlainLine(
                        "Watt vyuzitie",
                        timeline.map((point) => point.wattUtilizationPct),
                        "#dc5f0c",
                        { yAxisID: "y1" }
                    ),
                    datasetPlainLine(
                        "SSR priemer",
                        timeline.map((point) => point.relayAverageLoadPct),
                        "#0f766e",
                        { yAxisID: "y1", borderDash: [8, 4] }
                    )
                ],
                options: {
                    ...defaultChartOptions,
                    scales: {
                        ...defaultChartOptions.scales,
                        y: {
                            display: false
                        },
                        y1: {
                            display: true,
                            position: "left",
                            min: 0,
                            max: 100,
                            grid: { color: "rgba(24,33,31,0.06)" },
                            ticks: {
                                color: "#66726f",
                                callback(value) {
                                    return `${value} %`;
                                }
                            }
                        },
                        y2: {
                            display: true,
                            position: "right",
                            min: 0,
                            max: relayChannelCount,
                            grid: { drawOnChartArea: false },
                            ticks: {
                                color: "#66726f",
                                precision: 0
                            }
                        }
                    }
                }
            };
        }

        return {
            type: "line",
            datasets: [
                datasetLine(
                    "PV vykon",
                    timeline.map((point) => point.pvKw),
                    "#d97706",
                    "rgba(217,119,6,0.28)",
                    "rgba(217,119,6,0.02)"
                ),
                datasetLine(
                    "Spotreba",
                    timeline.map((point) => point.consumptionKw),
                    "#18211f",
                    "rgba(24,33,31,0.14)",
                    "rgba(24,33,31,0.02)"
                ),
                datasetPlainLine(
                    "Siet",
                    timeline.map((point) => point.gridKw),
                    "#2563eb",
                    { borderWidth: 2.3 }
                ),
                datasetPlainLine(
                    "Batéria",
                    timeline.map((point) => point.batteryKw),
                    "#7c3aed"
                ),
                datasetPlainLine(
                    "WattRouter",
                    timeline.map((point) => point.wattKw),
                    "#dc5f0c"
                ),
                datasetPlainLine(
                    "SOC",
                    timeline.map((point) => point.soC),
                    "#4f46e5",
                    { yAxisID: "y1", borderDash: [6, 4] }
                )
            ],
            options: {
                ...defaultChartOptions,
                scales: {
                    ...defaultChartOptions.scales,
                    y1: {
                        display: true,
                        position: "right",
                        min: 0,
                        max: 100,
                        grid: { drawOnChartArea: false },
                        ticks: {
                            color: "#66726f",
                            callback(value) {
                                return `${value} %`;
                            }
                        }
                    }
                }
            }
        };
    };

    const renderOverviewChart = () => {
        const canvas = document.getElementById("overviewChart");
        if (!canvas) {
            return;
        }

        if (overviewChart) {
            overviewChart.destroy();
        }

        const config = buildOverviewConfig();
        overviewChart = new Chart(canvas, {
            type: config.type,
            data: {
                labels: timeline.map((point) => point.label),
                datasets: config.datasets
            },
            options: config.options
        });
    };

    const renderHistoryChart = () => {
        const canvas = document.getElementById("historyChart");
        if (!canvas) {
            return;
        }

        if (historyChart) {
            historyChart.destroy();
        }

        const slice = getHistorySlice();
        historyChart = new Chart(canvas, {
            data: {
                labels: slice.map((point) => point.label),
                datasets: [
                    {
                        type: "bar",
                        label: "PV",
                        data: slice.map((point) => point.pv),
                        backgroundColor: "rgba(217,119,6,0.72)",
                        borderRadius: 10
                    },
                    {
                        type: "bar",
                        label: "Spotreba",
                        data: slice.map((point) => point.consumption),
                        backgroundColor: "rgba(24,33,31,0.52)",
                        borderRadius: 10
                    },
                    datasetPlainLine(
                        "Import",
                        slice.map((point) => point.import),
                        "#2563eb"
                    ),
                    datasetPlainLine(
                        "Export",
                        slice.map((point) => point.export),
                        "#0f766e"
                    ),
                    datasetPlainLine(
                        "Sebestacnost",
                        slice.map((point) => point.selfSufficiencyPct),
                        "#7c3aed",
                        { yAxisID: "y1" }
                    )
                ]
            },
            options: {
                ...defaultChartOptions,
                scales: {
                    ...defaultChartOptions.scales,
                    y1: {
                        position: "right",
                        min: 0,
                        max: 100,
                        grid: { drawOnChartArea: false },
                        ticks: {
                            color: "#66726f",
                            callback(value) {
                                return `${value} %`;
                            }
                        }
                    }
                }
            }
        });
    };

    const updateLiveVisuals = (live) => {
        if (!live) {
            return;
        }

        const pvKw = asNumber(live.pvTotal ?? live.pvPower);
        const inverterKw = asNumber(live.inverterPower);
        const gridKw = asNumber(live.gridPower);
        const batteryKw = asNumber(live.batteryPower);
        const wattKw = asNumber(live.wattPowerKw);
        const consumptionKw = asNumber(live.consumption);
        const soc = clamp(live.soc, 0, 100);
        const pvSat = clamp(live.pvSaturationPct, 0, 100);
        const wattUtil = clamp(live.wattUtilizationPct, 0, 100);
        const relayAverage = clamp(live.relayAverageLoadPct, 0, 100);
        const relayCount = asNumber(live.relayCount);
        const batteryTemp = asNumber(live.batteryTemperature);
        const relayStates = Array.isArray(live.relayStates) ? live.relayStates : [];

        setText("live-pv", kw(pvKw));
        setText("live-inverter", kw(inverterKw));
        setText("live-consumption", kw(consumptionKw));
        setText("live-grid", kw(gridKw));
        setText("live-battery", kw(batteryKw));
        setText("live-soc", pct(soc));
        setText("live-watt", kw(wattKw));
        setText("live-updated-at", formatTimestamp(live.time));
        setText("live-pv-saturation", pct(pvSat, 1));
        setText("live-watt-util", pct(wattUtil, 1));
        setText("live-relay-average", pct(relayAverage, 1));

        setWidth("live-soc-bar", soc);
        setWidth("live-pv-bar", pvSat);
        setWidth("live-watt-bar", wattUtil);
        setWidth("live-relay-bar", relayAverage);

        setText("flow-pv-kw", kw(pvKw));
        setText("flow-battery-kw", kw(batteryKw));
        setText("flow-inverter-kw", kw(inverterKw));
        setText("flow-home-kw", kw(consumptionKw));
        setText("flow-grid-kw", kw(gridKw));
        setText("flow-watt-kw", kw(wattKw));

        setText("flow-pv-note", `${pct(pvSat, 1)} z ${installedPvKw.toFixed(1)} kWp`);
        setText(
            "flow-battery-note",
            `${pct(soc)} SOC${batteryTemp > 0 ? ` | ${batteryTemp.toFixed(1)} C` : ""} | ${batteryModeLabel(batteryKw)}`
        );
        setText("flow-inverter-note", `AC uzol | dom ${kw(consumptionKw)}`);
        setText("flow-grid-note", flowDirectionLabel(gridKw));
        setText("flow-watt-note", `${pct(wattUtil, 1)} vytazenie | ${relayCount.toFixed(0)} aktivne`);

        setWidth("flow-pv-fill", pvSat);
        setWidth("flow-battery-fill", soc);
        setWidth("flow-watt-fill", wattUtil);

        setFlowLink("flow-link-pv-inverter", pvKw > 0.05);
        setFlowLink("flow-link-battery-inverter", Math.abs(batteryKw) > 0.05, batteryKw > 0);
        setFlowLink("flow-link-inverter-home", consumptionKw > 0.05);
        setFlowLink("flow-link-inverter-grid", Math.abs(gridKw) > 0.05, gridKw < 0);
        setFlowLink("flow-link-inverter-watt", wattKw > 0.05);

        renderRelayChips(relayStates);
    };

    const fetchLive = async () => {
        if (!bootstrap.liveEndpoint) {
            return;
        }

        try {
            const response = await fetch(bootstrap.liveEndpoint, {
                headers: { "X-Requested-With": "XMLHttpRequest" }
            });

            if (!response.ok) {
                return;
            }

            const live = await response.json();
            updateLiveVisuals(live);
        } catch (error) {
            console.error("Dashboard live refresh failed", error);
        }
    };

    document.querySelectorAll("[data-chart-view]").forEach((button) => {
        button.addEventListener("click", () => {
            overviewMode = button.dataset.chartView || "balance";
            document.querySelectorAll("[data-chart-view]").forEach((target) => {
                target.classList.toggle("is-active", target === button);
            });
            renderOverviewChart();
        });
    });

    document.querySelectorAll("[data-history-window]").forEach((button) => {
        button.addEventListener("click", () => {
            historyWindow = button.dataset.historyWindow || "7";
            document.querySelectorAll("[data-history-window]").forEach((target) => {
                target.classList.toggle("is-active", target === button);
            });
            renderHistoryChart();
        });
    });

    renderOverviewChart();
    renderHistoryChart();
    renderRelayChips(bootstrap.initialLive?.relayStates ?? []);
    updateLiveVisuals(bootstrap.initialLive);

    if (refreshSeconds > 0) {
        window.setInterval(fetchLive, refreshSeconds * 1000);
    }
})();
