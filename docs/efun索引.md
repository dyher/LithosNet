# LithosNet efun（API）索引

> 繁體中文。參考 Neolith／FluffOS 文件形狀，更詳細並附範例。
> 盤點自 driver 原始碼註冊表：**共 636 個 efun**（FluffOS 對齊 508 加 MMORPG/相容擴充）。
> 詳細頁：[efun-詳細-A.md](efun-詳細-A.md)、[efun-詳細-B.md](efun-詳細-B.md)、[efun-詳細-C.md](efun-詳細-C.md)、[efun-詳細-D.md](efun-詳細-D.md)，636/636 全詳細（簽名、參數、回傳、範例、注意）；高頻速查見 [efun-高頻詳細.md](efun-高頻詳細.md)。LPC 教學見 [LPC教學/README.md](LPC教學/README.md)。
> 未標詳細者簽名以 FluffOS/Neolith 原文件為準，行為差異會在詳細頁明說。


## 陣列（32）

`allocate`、`allocate_mapping`、`array_difference`、`array_intersect`、`array_subset`、`array_sum`、`array_union`、`array_xor`、`arrayp`、`copy`、`deep_copy`、`each`、`element_of`、`filter`、`filter_array`、`flat_array`、`keys`、`map`、`map_array`、`map_delete`、`mapp`、`max`、`member_array`、`min`、`pointerp`、`reverse_array`、`shuffle`、`sizeof_array`、`sort_array`、`unique_array`、`unique_mapping`、`values`


## 相容層（舊 lib/遊戲相容）（84）

`add_save_2`、`add_to_scene`、`compat_save_id`、`compat_stub_log`、`compat_stub_stats`、`db_sys_info`、`db_user_authentic`、`db_user_check`、`db_user_clear`、`db_user_exist`、`db_user_fee`、`db_user_quit`、`db_user_restore`、`db_user_save`、`delete_save_2`、`get_block`、`get_char_picid`、`get_d`、`get_effect`、`get_effect_3`、`get_effect_dbase`、`get_exchange_result`、`get_exchange_urs_string`、`get_file_name`、`get_heart_count_2`、`get_heart_timer`、`get_invisible`、`get_ip_name`、`get_jumpin`、`get_machine_model_number`、`get_map_max_x`、`get_map_max_y`、`get_map_object`、`get_near_object`、`get_range_object`、`get_range_object_2`、`get_save_2`、`get_scene_object`、`get_scene_object_2`、`get_valid_xy`、`get_verb`、`get_x`、`get_xy_point`、`get_y`、`get_z`、`getoid`、`gone_time`、`have_scene_object`、`inside_jumpin`、`is_god`、`log_file`、`move_item`、`move_object`、`notify`、`passwd_decrypt`、`random100`、`range_value`、`rawurlencode`、`record_login`、`remove_block`、`remove_from_scene`、`remove_item`、`send_user`、`set_block`、`set_d`、`set_effect`、`set_effect_2`、`set_effect_dbase`、`set_invisible`、`set_map_object`、`set_save_2`、`set_x`、`set_y`、`set_z`、`short_time`、`short_time_2`、`sizeof_inventory`、`sizeof_xy_point`、`strchr`、`strlwr`、`strupr`、`tell_user`、`time2`、`write_user`


## 資料庫（8）

`async_db_exec`、`db_close`、`db_commit`、`db_connect`、`db_exec`、`db_fetch`、`db_rollback`、`db_status`


## FFI 原生擴充（18）

`ffi_address`、`ffi_alloc`、`ffi_call`、`ffi_callback`、`ffi_callback_addr`、`ffi_callback_free`、`ffi_error`、`ffi_free`、`ffi_load`、`ffi_peek`、`ffi_prepare`、`ffi_read`、`ffi_sizeof`、`ffi_status`、`ffi_struct_layout`、`ffi_symbol`、`ffi_unload`、`ffi_write`


## 檔案（23）

`compress_file`、`cp`、`crc32`、`file_exists`、`file_length`、`file_size`、`get_dir`、`link`、`mkdir`、`read_buffer`、`read_bytes`、`read_file`、`rename`、`restore_from_string`、`restore_object`、`rm`、`rmdir`、`save_object`、`stat`、`uncompress_file`、`write_buffer`、`write_bytes`、`write_file`


## 健康探針（1）

`mmorpg_health`


## Mapping（22）

`allocate_buffer`、`buffer_to_string`、`bufferp`、`classp`、`floatp`、`functionp`、`intp`、`m_indices`、`m_sizeof`、`m_values`、`mapp`、`nullp`、`objectp`、`pointerp`、`stringp`、`to_array`、`to_float`、`to_int`、`to_mapping`、`to_string`、`typeof`、`undefinedp`


## 數學（29）

`abs`、`acos`、`angle`、`asin`、`atan`、`ceil`、`cos`、`distance`、`dotprod`、`dump_prog`、`exp`、`floor`、`intp`、`log`、`log10`、`matrix`、`norm`、`perf_counter_ns`、`pow`、`random`、`real_time`、`restore_variable`、`round`、`save_variable`、`secure_random`、`sin`、`sprintf_number`、`sqrt`、`tan`


## 雜項/系統（132）

`__template_coerce`、`base64_decode`、`base64_encode`、`buffer_transcode`、`cache_stats`、`call_out`、`call_out_info`、`call_out_walltime`、`call_stack`、`catch`、`check_memory`、`classes`、`clear_debug_level`、`command`、`commands`、`compress`、`compressedp`、`debug_levels`、`debug_message`、`deep_inherit_list`、`disable_wizard`、`dump_file_descriptors`、`ed`、`ed_cmd`、`ed_start`、`enable_wizard`、`error`、`eval_cost`、`event`、`fetch_variable`、`find_call_out`、`from_json`、`get_os_env`、`has_gmcp`、`has_msdp`、`has_msp`、`has_mxp`、`has_zmp`、`hook_attach`、`hook_detach`、`hook_list`、`hook_proceed`、`hook_query`、`id_matrix`、`in_edit`、`in_input`、`include_list`、`inherit_list`、`inherits`、`is_daylight_savings_time`、`json_decode`、`json_encode`、`log2`、`lookat_rotate`、`lookat_rotate2`、`malloc_status`、`master`、`match_path`、`max_eval_cost`、`memory_summary`、`mud_status`、`network_stats`、`num_classes`、`pcre_match`、`pcre_replace`、`pcre_version`、`pluralize`、`program_info`、`promise_create`、`query_charmode`、`query_ed_mode`、`query_encoding`、`query_host_name`、`query_load_average`、`query_notify_destruct`、`query_num`、`query_privs`、`query_replaced_program`、`query_reset`、`query_snooping`、`receive`、`reclaim_objects`、`refs`、`reg_assoc`、`regexp`、`remove_call_out`、`remove_interactive`、`request_clean_up`、`reset_eval_cost`、`rotate_x`、`rotate_y`、`rotate_z`、`scale`、`send_gmcp`、`set_clean_up`、`set_debug_level`、`set_encoding`、`set_eval_limit`、`set_light`、`set_malloc_mask`、`set_notify_destruct`、`set_os_env`、`set_privs`、`set_reset`、`sha1`、`shallow_inherit_list`、`snoop`、`store_variable`、`strftime`、`strptime`、`sys_network_ports`、`telnet_ga`、`telnet_msp_oob`、`telnet_nop`、`test_load`、`throw`、`time_ns`、`to_buffer`、`to_json`、`trace`、`trace_end`、`trace_start`、`traceprefix`、`translate`、`uncompress`、`update_pluralize`、`version`、`virtualp`、`wizardp`、`zone_names`、`zone_offset`、`zonetime`


## MMORPG 引擎（LithosNet 擴充）（38）

`mmorpg_aoi`、`mmorpg_aoi_diff`、`mmorpg_checksum`、`mmorpg_combat_batch`、`mmorpg_crc32`、`mmorpg_distance2`、`mmorpg_entities_in_range`、`mmorpg_entity_add`、`mmorpg_entity_behavior`、`mmorpg_entity_behavior_info`、`mmorpg_entity_behavior_target`、`mmorpg_entity_behaviors`、`mmorpg_entity_move`、`mmorpg_entity_pos`、`mmorpg_entity_remove`、`mmorpg_entity_tick`、`mmorpg_env`、`mmorpg_frame`、`mmorpg_line_of_sight`、`mmorpg_map_blocked`、`mmorpg_map_create`、`mmorpg_map_destroy`、`mmorpg_map_info`、`mmorpg_map_load`、`mmorpg_map_set_blocked`、`mmorpg_pack`、`mmorpg_password_hash`、`mmorpg_password_info`、`mmorpg_password_verify`、`mmorpg_path`、`mmorpg_reset`、`mmorpg_tick_poll`、`mmorpg_tick_register`、`mmorpg_tick_unregister`、`mmorpg_ticks`、`mmorpg_unframe`、`mmorpg_unpack`、`mmorpg_xor`


## 物件/互動（95）

`add_action`、`all_inventory`、`apply`、`bind`、`call_other`、`children`、`clone_object`、`clonep`、`ctime`、`debug_info`、`deep_inventory`、`destruct`、`disable_commands`、`dump_file_descriptors`、`dumpallobj`、`enable_commands`、`environment`、`evaluate`、`exec`、`export_uid`、`file_name`、`find_living`、`find_object`、`find_player`、`first_inventory`、`functionp`、`get_char`、`get_config`、`geteuid`、`geteuid_obj`、`getuid`、`input_to`、`interactive`、`lambda`、`living`、`livings`、`load_object`、`localtime`、`memory_info`、`message`、`move_object`、`new`、`next_inventory`、`notify_fail`、`objectp`、`objects`、`origin`、`present`、`previous_object`、`query_heart_beat`、`query_idle`、`query_ip_name`、`query_ip_number`、`query_ip_port`、`query_notify_fail`、`query_shadowing`、`query_snoop`、`query_verb`、`recompile_object`、`reload_object`、`remove`、`remove_action`、`remove_get_char`、`remove_shadow`、`replace_program`、`replaceable`、`request_term_type`、`reset`、`rusage`、`say`、`set_author`、`set_config`、`set_euid`、`set_heart_beat`、`set_hide`、`set_living_name`、`set_prompt`、`set_this_player`、`set_uid`、`seteuid`、`shadow`、`shout`、`shutdown`、`snoop`、`swap`、`tell_object`、`tell_room`、`this_interactive`、`this_object`、`this_player`、`time`、`uptime`、`userp`、`users`、`write`


## Parser（8）

`parse_add_rule`、`parse_add_synonym`、`parse_dump`、`parse_init`、`parse_my_rules`、`parse_refresh`、`parse_remove`、`parse_sentence`


## 正規表示式 PCRE（14）

`pcre_assoc`、`pcre_cache`、`pcre_cache_pattern`、`pcre_config`、`pcre_convert`、`pcre_extract`、`pcre_flags`、`pcre_get_substrings`、`pcre_info`、`pcre_match`、`pcre_match_all`、`pcre_replace`、`pcre_replace_callback`、`pcre_version`


## 效能分析（3）

`mmorpg_profile`、`mmorpg_profile_reset`、`mmorpg_profile_set_enabled`


## Promise/非同步（23）

`async_getdir`、`async_info`、`async_read`、`async_write`、`async_yield`、`break_cycles`、`call_out_promise`、`defer`、`has_cycle`、`promise_all`、`promise_all_settled`、`promise_any`、`promise_cancel`、`promise_catch`、`promise_create`、`promise_info`、`promise_race`、`promise_reject`、`promise_resolve`、`promise_result`、`promise_status`、`promise_then`、`promisep`


## 協定封包（12）

`mmorpg_proto_decode`、`mmorpg_proto_define`、`mmorpg_proto_encode`、`mmorpg_proto_list`、`mmorpg_proto_remove`、`mmorpg_session_close`、`mmorpg_session_create`、`mmorpg_session_encode`、`mmorpg_session_encode_broadcast`、`mmorpg_session_feed`、`mmorpg_session_info`、`mmorpg_session_state`


## 資源表（6）

`mmorpg_parse_grid`、`mmorpg_parse_kv`、`mmorpg_parse_libconfig`、`mmorpg_parse_table`、`mmorpg_parse_yaml`、`mmorpg_parse_yaml_file`


## 腳本橋（14）

`mmorpg_brace_extract`、`mmorpg_script_clear_functions`、`mmorpg_script_close`、`mmorpg_script_compile`、`mmorpg_script_compile_info`、`mmorpg_script_current`、`mmorpg_script_functions`、`mmorpg_script_info`、`mmorpg_script_list`、`mmorpg_script_parse`、`mmorpg_script_register_function`、`mmorpg_script_resume`、`mmorpg_script_run`、`mmorpg_script_sessions`


## Socket（14）

`socket_accept`、`socket_acquire`、`socket_address`、`socket_bind`、`socket_close`、`socket_connect`、`socket_create`、`socket_error`、`socket_get_option`、`socket_listen`、`socket_release`、`socket_set_option`、`socket_status`、`socket_write`


## 儲存（12）

`mmorpg_store_all`、`mmorpg_store_close`、`mmorpg_store_delete`、`mmorpg_store_get`、`mmorpg_store_info`、`mmorpg_store_keys`、`mmorpg_store_list`、`mmorpg_store_open`、`mmorpg_store_put`、`mmorpg_store_set_version`、`mmorpg_store_snapshot`、`mmorpg_store_version`


## 字串（44）

`assemble_class`、`base_name`、`capitalize`、`char_to_utf8`、`clear_bit`、`crypt`、`explode`、`explode_reversible`、`fetch_class_member`、`floatp`、`function_exists`、`function_owner`、`functions`、`hash`、`implode`、`intp`、`lower_case`、`ltrim`、`next_bit`、`oldcrypt`、`printf`、`repeat_string`、`replace_string`、`rtrim`、`set_bit`、`sizeof`、`sprintf`、`sprintf_old`、`store_class_member`、`strcmp`、`string_decode`、`string_difference`、`string_encode`、`stringp`、`strlen`、`strsrch`、`strwidth`、`terminal_colour`、`test_bit`、`to_float`、`to_int`、`trim`、`upper_case`、`utf8_to_char`


## 傳輸/www（16）

`mmorpg_broadcast`、`mmorpg_conn_close`、`mmorpg_conn_flush`、`mmorpg_conn_info`、`mmorpg_conn_send`、`mmorpg_conn_send_raw`、`mmorpg_connect`、`mmorpg_connections`、`mmorpg_http_listen`、`mmorpg_listen`、`mmorpg_listener_close`、`mmorpg_listener_info`、`mmorpg_listener_set_rate`、`mmorpg_listeners`、`mmorpg_transport_poll`、`mmorpg_wsproxy_listen`


## Worker（5）

`mmorpg_job_cancel`、`mmorpg_job_config`、`mmorpg_job_info`、`mmorpg_job_poll`、`mmorpg_job_submit`
