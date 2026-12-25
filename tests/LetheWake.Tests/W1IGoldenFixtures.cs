namespace LetheWake.Tests;

/// <summary>
/// The 18 frozen v1.0.0 golden mapping cases (Q evidence, read-only). The configs are embedded copies so the
/// golden check runs offline in any checkout; expected values are never recomputed from the implementation.
/// </summary>
internal static class W1IGoldenFixtures
{
    internal sealed record GoldenCase(string Id, string MappingHash, string SourceKey, string TargetKey, string ConfigJson);

    internal static readonly GoldenCase[] Cases =
    [
        new("v1-default", "b6c93a22dddac95064729eb7cc375d2df118490bb910bcb076b9b68afcbea896", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Sources": {
                "src": {
                  "Kind": "Oracle",
                  "InstanceId": "w0q-oracle-01"
                }
              },
              "Doris": {
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "BeHttpEndpoints": "http://127.0.0.1:8040",
                "DirectToBe": false,
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "w0q_db",
                "Compression": "Zstd"
              },
              "Tables": [
                {
                  "Name": "orders_sync",
                  "PipelineId": "orders_sync",
                  "Initialization": "RequireFull",
                  "SourceName": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "IncrementalStrategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v1-direct-to-be-true", "ffc7ad22d252834d499c4bdc784cde0806a511fe580ff3e63f87d992ddddfcf3", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Sources": {
                "src": {
                  "Kind": "Oracle",
                  "InstanceId": "w0q-oracle-01"
                }
              },
              "Doris": {
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "BeHttpEndpoints": "http://127.0.0.1:8040",
                "DirectToBe": true,
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "w0q_db",
                "Compression": "Zstd"
              },
              "Tables": [
                {
                  "Name": "orders_sync",
                  "PipelineId": "orders_sync",
                  "Initialization": "RequireFull",
                  "SourceName": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "IncrementalStrategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v1-cluster-id", "f8f60ca4624351f4d18538fc6b1e1089eede3313823de254be4ae0187e4e0846", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "5aa2186ff96554085917ef46a0dab1703fa7ad12fd2d66aaaeade39d90232fc0", """
            {
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Sources": {
                "src": {
                  "Kind": "Oracle",
                  "InstanceId": "w0q-oracle-01"
                }
              },
              "Doris": {
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "BeHttpEndpoints": "http://127.0.0.1:8040",
                "DirectToBe": false,
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "w0q_db",
                "Compression": "Zstd",
                "ClusterId": "w0q-cluster"
              },
              "Tables": [
                {
                  "Name": "orders_sync",
                  "PipelineId": "orders_sync",
                  "Initialization": "RequireFull",
                  "SourceName": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "IncrementalStrategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v1-no-columns", "7fdfcd9b4069007a4b3a10eba28f7618da12186fd074731d4c2917bdfd0faa5e", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Sources": {
                "src": {
                  "Kind": "Oracle",
                  "InstanceId": "w0q-oracle-01"
                }
              },
              "Doris": {
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "BeHttpEndpoints": "http://127.0.0.1:8040",
                "DirectToBe": false,
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "w0q_db",
                "Compression": "Zstd"
              },
              "Tables": [
                {
                  "Name": "orders_sync",
                  "PipelineId": "orders_sync",
                  "Initialization": "RequireFull",
                  "SourceName": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "TargetTable": "ods_orders",
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "IncrementalStrategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v1-empty-columns", "7fdfcd9b4069007a4b3a10eba28f7618da12186fd074731d4c2917bdfd0faa5e", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Sources": {
                "src": {
                  "Kind": "Oracle",
                  "InstanceId": "w0q-oracle-01"
                }
              },
              "Doris": {
                "FeHttpEndpoints": "http://127.0.0.1:8030",
                "BeHttpEndpoints": "http://127.0.0.1:8040",
                "DirectToBe": false,
                "QueryHost": "127.0.0.1",
                "QueryPort": 9030,
                "Database": "w0q_db",
                "Compression": "Zstd"
              },
              "Tables": [
                {
                  "Name": "orders_sync",
                  "PipelineId": "orders_sync",
                  "Initialization": "RequireFull",
                  "SourceName": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "TargetTable": "ods_orders",
                  "Columns": [],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "IncrementalStrategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-default", "b6c93a22dddac95064729eb7cc375d2df118490bb910bcb076b9b68afcbea896", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-default-empty-transforms", "b6c93a22dddac95064729eb7cc375d2df118490bb910bcb076b9b68afcbea896", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": []
                }
              ]
            }
            """),
        new("v2-default-null-transforms", "b6c93a22dddac95064729eb7cc375d2df118490bb910bcb076b9b68afcbea896", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": null
                }
              ]
            }
            """),
        new("v2-direct-to-be-true", "ffc7ad22d252834d499c4bdc784cde0806a511fe580ff3e63f87d992ddddfcf3", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": true,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-cluster-id", "f8f60ca4624351f4d18538fc6b1e1089eede3313823de254be4ae0187e4e0846", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "5aa2186ff96554085917ef46a0dab1703fa7ad12fd2d66aaaeade39d90232fc0", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  },
                  "InstanceId": "w0q-cluster"
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-transform", "3f67046a9f650db16eed9b9a99064567356383b6253ca7e608ef0c34ece44167", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": [
                    {
                      "ProviderId": "example.status.map",
                      "SemanticVersion": 1,
                      "OptionsVersion": 1,
                      "Options": {
                        "Column": "status",
                        "Mapping": {
                          "A": "Active",
                          "B": "Blocked"
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """),
        new("v2-transform-optionsversion-2", "3f67046a9f650db16eed9b9a99064567356383b6253ca7e608ef0c34ece44167", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": [
                    {
                      "ProviderId": "example.status.map",
                      "SemanticVersion": 1,
                      "OptionsVersion": 2,
                      "Options": {
                        "Column": "status",
                        "Mapping": {
                          "A": "Active",
                          "B": "Blocked"
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """),
        new("v2-transform-semanticversion-2", "42bb1746ec6868e6c4146a4c94e66a4bc7a9e81df9a80ad636adeed07e8afd02", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": [
                    {
                      "ProviderId": "example.status.map",
                      "SemanticVersion": 2,
                      "OptionsVersion": 1,
                      "Options": {
                        "Column": "status",
                        "Mapping": {
                          "A": "Active",
                          "B": "Blocked"
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """),
        new("v2-transform-reordered-options", "3f67046a9f650db16eed9b9a99064567356383b6253ca7e608ef0c34ece44167", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120,
                  "Transforms": [
                    {
                      "ProviderId": "example.status.map",
                      "SemanticVersion": 1,
                      "OptionsVersion": 1,
                      "Options": {
                        "Column": "status",
                        "Mapping": {
                          "B": "Blocked",
                          "A": "Active"
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """),
        new("v2-external-source", "e0708b8cf4454175e4ed2e11f20797880c231115f57b607cdd4074ef62dbec0d", "be35c41486967abd8a97574f7455b04781f8f82cbd803a5e3825b5db027bf4a6", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                },
                "src": {
                  "Role": "source",
                  "ProviderId": "example.orders.ndjson",
                  "InstanceId": "w0q-example-input-01",
                  "Options": {
                    "Mode": "ordered",
                    "Depth": 3,
                    "z": 1,
                    "a": 2
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "orderedSequence",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-external-target", "c1f8bf36aa87934422f2585744fcbdead237fe647a09df42840277bffdcde28c", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "2f05ce7944a703c81b882632263dec63593a2c62b27fd1b629d906532f2ac109", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                },
                "audit": {
                  "Role": "sink",
                  "ProviderId": "example.audit.ledger",
                  "InstanceId": "w0q-example-output-01",
                  "Options": {
                    "Tag": "w0q",
                    "Flush": false
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "audit",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-full", "4c3b64e7d035372405f2256727fd564172795680850b60f6d94dc3a2e2671ca5", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "Columns": [
                    "ORDER_ID",
                    "QTY",
                    "UPDATE_TIME"
                  ],
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "full",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
        new("v2-no-columns", "7fdfcd9b4069007a4b3a10eba28f7618da12186fd074731d4c2917bdfd0faa5e", "461322cf14c9a144f42a8a36a13d2d2cd30f02e248af17e1931e0e481a097a66", "7c9769351c8dc5f6ca1236b8c5173c9d83b72a4aba14521aaf534dcfb51fa09e", """
            {
              "FormatVersion": 2,
              "ProjectName": "w0q-golden",
              "StateDbPath": "w0q-golden.state.db",
              "Connections": {
                "src": {
                  "Role": "source",
                  "ProviderId": "lethewake.oracle",
                  "InstanceId": "w0q-oracle-01",
                  "Options": {
                    "FetchSizeBytes": 4194304,
                    "CommandTimeoutSeconds": 300
                  }
                },
                "doris": {
                  "Role": "sink",
                  "ProviderId": "lethewake.doris",
                  "Options": {
                    "FeHttpEndpoints": "http://127.0.0.1:8030",
                    "BeHttpEndpoints": "http://127.0.0.1:8040",
                    "DirectToBe": false,
                    "QueryHost": "127.0.0.1",
                    "QueryPort": 9030,
                    "Database": "w0q_db",
                    "Compression": "Zstd"
                  }
                }
              },
              "Pipelines": [
                {
                  "PipelineId": "orders_sync",
                  "Name": "orders_sync",
                  "Source": "src",
                  "SourceSchema": "W0Q",
                  "SourceTable": "ORDERS",
                  "Target": "doris",
                  "TargetTable": "ods_orders",
                  "PrimaryKeys": [
                    "ORDER_ID"
                  ],
                  "PartitionColumn": "UPDATE_TIME",
                  "UpdateTimeColumn": "UPDATE_TIME",
                  "Initialization": "RequireFull",
                  "Strategy": "UpdateTime",
                  "Parallelism": 2,
                  "WriteParallelism": 2,
                  "BatchRowCount": 2,
                  "MaxBatchBytes": 16777216,
                  "LookbackSeconds": 120
                }
              ]
            }
            """),
    ];
}
