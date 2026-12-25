#include "main.h"
void print(const std::string& message){std::cerr<<message<<std::endl;}
void print_progress_bar(const double&,const double&){}
void erase_progress_bar(){}
void assert(const bool& ok,const std::string& msg,const std::string&,const std::string&,const std::string&,const uint32_t&){
 if(!ok) throw std::runtime_error(msg);
}
int main(int argc,char**argv){
 try{
  std::filesystem::path output;
  bool force=false;
  for(int i=2;i<argc;i++){
    std::string a(argv[i]);
    if(a=="-o"&&i+1<argc)output=argv[++i];
    else if(a=="-f") force=true;
    else if(a!="-s")return 2;
  }
  if(output.empty())return 2;
  std::filesystem::create_directories(output);
  auto out=output/std::filesystem::path(argv[1]).filename().replace_extension(".lua");
  Bytecode b(argv[1]); Ast a(b,false,false); Lua l(b,a,out.string(),force,false,false);
  b();a();l();
 }catch(const std::exception& e){print(e.what());return 1;}
}
std::string byte_to_string(const uint8_t& byte) {
	char string[] = "0x00";
	uint8_t digit;
	
	for (uint8_t i = 2; i--;) {
		digit = (byte >> i * 4) & 0xF;
		string[3 - i] = digit >= 0xA ? 'A' + digit - 0xA : '0' + digit;
	}

	return string;
}
